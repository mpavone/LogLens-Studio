using LogLens.Core.Settings;

namespace LogLens.Core.Tests.Settings;

public sealed class ConfigDirectoryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "loglens-cfgdir-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static void WriteSettings(string dir, string json)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "settings.json"), json);
    }

    [Fact]
    public void Migrate_CopiesLegacySettingsAndKeepsOldDir()
    {
        var legacy = Path.Combine(_dir, "MLogPad");
        var target = Path.Combine(_dir, "LogLens");
        WriteSettings(legacy, """{"fontSize":17}""");
        Directory.CreateDirectory(Path.Combine(legacy, "sub"));
        File.WriteAllText(Path.Combine(legacy, "sub", "extra.txt"), "x");

        Assert.True(ConfigDirectory.MigrateFrom(legacy, target));

        Assert.Equal("""{"fontSize":17}""", File.ReadAllText(Path.Combine(target, "settings.json")));
        Assert.True(File.Exists(Path.Combine(target, "sub", "extra.txt")));
        Assert.True(File.Exists(Path.Combine(legacy, "settings.json")));   // the old dir is never deleted
        Assert.Equal(["LogLens", "MLogPad"], Directory.GetDirectories(_dir).Select(Path.GetFileName).Order().ToArray());
    }

    [Fact]
    public void Migrate_SkipsWhenNewDirExistsOrNoLegacyDir()
    {
        var legacy = Path.Combine(_dir, "MLogPad");
        var target = Path.Combine(_dir, "LogLens");
        Assert.False(ConfigDirectory.MigrateFrom(legacy, target));   // nothing to migrate
        Assert.False(Directory.Exists(target));

        WriteSettings(legacy, "legacy");
        WriteSettings(target, "new");
        Assert.False(ConfigDirectory.MigrateFrom(legacy, target));   // never overwrites the new dir
        Assert.Equal("new", File.ReadAllText(Path.Combine(target, "settings.json")));
    }

    [Fact]
    public void Linux_ResolveAndMigrate_MovesOldMLogPadSettingsOnFirstStart()
    {
        if (!OperatingSystem.IsLinux()) return;
        var old = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _dir);
            WriteSettings(Path.Combine(_dir, "mlogpad"), """{"tabWidth":8}""");

            var dir = ConfigDirectory.ResolveAndMigrate();

            Assert.Equal(Path.Combine(_dir, "loglens"), dir);
            Assert.Equal("""{"tabWidth":8}""", File.ReadAllText(Path.Combine(dir, "settings.json")));
            Assert.True(Directory.Exists(Path.Combine(_dir, "mlogpad")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", old);
        }
    }

    [Fact]
    public void Linux_HonorsXdg()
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
