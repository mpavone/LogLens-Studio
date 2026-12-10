using MLogPad.Gui.Settings;

namespace MLogPad.Gui.Tests;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mlogpad-settings-" + Guid.NewGuid().ToString("N"));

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
    public void ConfigDirectory_Linux_HonorsXdg()
    {
        if (!OperatingSystem.IsLinux()) return;
        var old = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", "/tmp/xdg-test");
            Assert.Equal(Path.Combine("/tmp/xdg-test", "mlogpad"), ConfigDirectory.Resolve());
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", null);
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "mlogpad"),
                ConfigDirectory.Resolve());
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", old);
        }
    }
}
