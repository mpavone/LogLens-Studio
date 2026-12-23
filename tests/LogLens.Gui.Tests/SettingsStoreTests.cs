using LogLens.Core.Settings;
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
    [InlineData("{\"formatLineHeight\":10}", "formatLineHeight")]
    [InlineData("{\"formatLineHeight\":99999}", "formatLineHeight")]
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
        Assert.InRange(s.FormatLineHeight, AppSettings.MinFormatLineHeight, AppSettings.MaxFormatLineHeight);
    }

    [Fact]
    public void Load_FormatLineHeight_KeptAndRoundTrips()
    {
        var store = new SettingsStore(_dir);
        Assert.Equal(AppSettings.DefaultFormatLineHeight, store.Load().Settings.FormatLineHeight);
        store.Save(new AppSettings { FormatLineHeight = 333 });
        var (s, warning) = store.Load();
        Assert.Null(warning);
        Assert.Equal(333, s.FormatLineHeight);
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
    public void Save_ThenCoreRead_RoundTripsFormattedView()
    {
        var store = new SettingsStore(_dir);
        store.Save(new AppSettings { FormattedView = new FormattedViewSettings { Enabled = false, Indent = 4, MaxTempGiB = 2.5 } });

        var s = FormattedViewSettings.Read(Path.Combine(_dir, "settings.json"));

        Assert.False(s.Enabled);
        Assert.Equal(4, s.Indent);
        Assert.Equal(2.5, s.MaxTempGiB);
    }
}
