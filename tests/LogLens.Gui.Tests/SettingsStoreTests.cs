using LogLens.Gui.Settings;

namespace LogLens.Gui.Tests;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "loglens-settings-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    [Fact]
    public void Load_Missing_ReturnsDefaults()
    {
        var (s, warning) = new SettingsStore(_dir).Load();
        Assert.Null(warning);
        Assert.Empty(s.RecentFiles);
        Assert.Equal(13, s.FontSize);
        Assert.Equal(4, s.TabWidth);
        Assert.Equal("none", s.DefaultLockMode);
    }

    [Fact]
    public void Load_InvalidJson_DefaultsWithWarning()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), "{ not json");
        var (s, warning) = new SettingsStore(_dir).Load();
        Assert.False(string.IsNullOrWhiteSpace(warning));
        Assert.Equal(13, s.FontSize);
    }

    [Fact]
    public void Load_UnknownProperties_AreIgnored()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), "{\"tabWidth\":8,\"future\":true}");
        var (s, warning) = new SettingsStore(_dir).Load();
        Assert.Null(warning);
        Assert.Equal(8, s.TabWidth);
    }

    [Theory]
    [InlineData("{\"recentFiles\":null}", "recentFiles")]
    [InlineData("{\"tabWidth\":0}", "tabWidth")]
    [InlineData("{\"tabWidth\":99}", "tabWidth")]
    [InlineData("{\"fontSize\":-3}", "fontSize")]
    [InlineData("{\"fontSize\":500}", "fontSize")]
    [InlineData("{\"defaultLockMode\":\"bogus\"}", "defaultLockMode")]
    [InlineData("{\"defaultLockMode\":null}", "defaultLockMode")]
    [InlineData("{\"defaultLockMode\":\"Exclusive\"}", "defaultLockMode")]   // removed modes (never lock)
    [InlineData("{\"defaultLockMode\":\"write\"}", "defaultLockMode")]
    public void Load_OutOfRangeValues_AreCorrectedWithWarning(string json, string field)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), json);
        var (s, warning) = new SettingsStore(_dir).Load();
        Assert.Contains(field, warning);
        Assert.NotNull(s.RecentFiles);
        Assert.InRange(s.TabWidth, 1, 16);
        Assert.InRange(s.FontSize, 6, 72);
        Assert.Equal("none", s.DefaultLockMode);
    }

    [Fact]
    public void Load_ValidValues_NoWarning()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), "{\"tabWidth\":8,\"fontSize\":20,\"defaultLockMode\":\"Detached\"}");
        var (s, warning) = new SettingsStore(_dir).Load();
        Assert.Null(warning);
        Assert.Equal(8, s.TabWidth);
        Assert.Equal("Detached", s.DefaultLockMode);
    }

    [Fact]
    public void Save_Then_Load_RoundTrips()
    {
        var store = new SettingsStore(_dir);
        var saved = new AppSettings
        {
            FontFamily = "JetBrains Mono", FontSize = 15.5, TabWidth = 2, DefaultLockMode = "detached",
            RecentFiles = ["/a/b.log", "/c.log"],
        };
        store.Save(saved);
        var (loaded, warning) = store.Load();
        Assert.Null(warning);
        Assert.Equal(saved.FontFamily, loaded.FontFamily);
        Assert.Equal(saved.FontSize, loaded.FontSize);
        Assert.Equal(saved.TabWidth, loaded.TabWidth);
        Assert.Equal(saved.DefaultLockMode, loaded.DefaultLockMode);
        Assert.Equal(saved.RecentFiles, loaded.RecentFiles);
        Assert.Equal(["settings.json"], Directory.GetFiles(_dir).Select(Path.GetFileName).ToArray());
        Assert.Contains("\"fontSize\"", File.ReadAllText(Path.Combine(_dir, "settings.json")));
    }

    [Fact]
    public void ConfigDirectory_Migrate_CopiesLegacySettingsAndKeepsOldDir()
    {
        var legacy = Path.Combine(_dir, "MLogPad");
        var target = Path.Combine(_dir, "LogLens");
        new SettingsStore(legacy).Save(new AppSettings { RecentFiles = ["/var/log/a.log"], FontSize = 17, FontFamily = "DejaVu Sans Mono" });
        Directory.CreateDirectory(Path.Combine(legacy, "sub"));
        File.WriteAllText(Path.Combine(legacy, "sub", "extra.txt"), "x");

        Assert.True(ConfigDirectory.MigrateFrom(legacy, target));

        var (s, warning) = new SettingsStore(target).Load();
        Assert.Null(warning);
        Assert.Equal(["/var/log/a.log"], s.RecentFiles);
        Assert.Equal(17, s.FontSize);
        Assert.Equal("DejaVu Sans Mono", s.FontFamily);
        Assert.True(File.Exists(Path.Combine(target, "sub", "extra.txt")));
        Assert.True(File.Exists(Path.Combine(legacy, "settings.json")));   // the old dir is never deleted
        Assert.Equal(["LogLens", "MLogPad"], Directory.GetDirectories(_dir).Select(Path.GetFileName).Order().ToArray());
    }

    [Fact]
    public void ConfigDirectory_Migrate_SkipsWhenNewDirExistsOrNoLegacyDir()
    {
        var legacy = Path.Combine(_dir, "MLogPad");
        var target = Path.Combine(_dir, "LogLens");
        Assert.False(ConfigDirectory.MigrateFrom(legacy, target));   // nothing to migrate
        Assert.False(Directory.Exists(target));

        new SettingsStore(legacy).Save(new AppSettings { FontSize = 17 });
        new SettingsStore(target).Save(new AppSettings { FontSize = 20 });
        Assert.False(ConfigDirectory.MigrateFrom(legacy, target));   // never overwrites the new dir
        Assert.Equal(20, new SettingsStore(target).Load().Settings.FontSize);
    }

    [Fact]
    public void ConfigDirectory_Linux_ResolveAndMigrate_MovesOldMLogPadSettingsOnFirstStart()
    {
        if (!OperatingSystem.IsLinux()) return;
        var old = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _dir);
            new SettingsStore(Path.Combine(_dir, "mlogpad")).Save(new AppSettings { RecentFiles = ["/tmp/x.log"], TabWidth = 8 });

            var dir = ConfigDirectory.ResolveAndMigrate();

            Assert.Equal(Path.Combine(_dir, "loglens"), dir);
            var s = new SettingsStore(dir).Load().Settings;
            Assert.Equal(["/tmp/x.log"], s.RecentFiles);
            Assert.Equal(8, s.TabWidth);
            Assert.True(Directory.Exists(Path.Combine(_dir, "mlogpad")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", old);
        }
    }

    [Fact]
    public void ConfigDirectory_Linux_HonorsXdg()
    {
        if (!OperatingSystem.IsLinux()) return;
        var old = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", "/tmp/xdg-test");
            Assert.Equal(Path.Combine("/tmp/xdg-test", "loglens"), ConfigDirectory.Resolve());
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", null);
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "loglens"),
                ConfigDirectory.Resolve());
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", old);
        }
    }
}
