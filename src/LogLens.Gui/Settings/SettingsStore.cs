using System.Text.Json;
using LogLens.Core.Settings;

namespace LogLens.Gui.Settings;

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _directory;

    public SettingsStore(string directory) => _directory = directory;

    private string FilePath => Path.Combine(_directory, "settings.json");

    /// <summary>Missing file gives defaults without a warning; unreadable or invalid content gives defaults and a warning.</summary>
    public (AppSettings Settings, string? Warning) Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return (new AppSettings(), null);
            var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options);
            return s is null
                ? (new AppSettings(), "Settings file is empty; using defaults.")
                : Sanitize(s);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return (new AppSettings(), $"Could not read settings ({e.Message}); using defaults.");
        }
    }

    /// <summary>The read modes (LogLens never locks files; a removed "write"/"exclusive" resets to "none").</summary>
    private static readonly string[] LockModes = ["detached", "none"];

    private static (AppSettings Settings, string? Warning) Sanitize(AppSettings s)
    {
        var fixes = new List<string>();
        if (s.RecentFiles is null)
        {
            s = s with { RecentFiles = [] };
            fixes.Add("recentFiles");
        }
        else if (RecentFileList.Normalize(s.RecentFiles) is var recent && !recent.SequenceEqual(s.RecentFiles))
        {
            s = s with { RecentFiles = recent };   // blank entries, duplicates, more than the maximum
            fixes.Add("recentFiles");
        }
        if (s.TabWidth is < 1 or > 16)
        {
            s = s with { TabWidth = 4 };
            fixes.Add("tabWidth");
        }
        if (double.IsNaN(s.FontSize) || s.FontSize is < 6 or > 72)
        {
            s = s with { FontSize = 13 };
            fixes.Add("fontSize");
        }
        if (s.DefaultLockMode is null || !LockModes.Contains(s.DefaultLockMode.ToLowerInvariant()))
        {
            s = s with { DefaultLockMode = "none" };
            fixes.Add("defaultLockMode");
        }
        if (s.FormattedView is null)
        {
            s = s with { FormattedView = new FormattedViewSettings() };
            fixes.Add("formattedView");
        }
        if (s.FormattedView.Indent is not (2 or 4))
        {
            s = s with { FormattedView = s.FormattedView with { Indent = 2 } };
            fixes.Add("formattedView.indent");
        }
        if (!double.IsFinite(s.FormattedView.MaxTempGiB) || s.FormattedView.MaxTempGiB < 0)
        {
            s = s with { FormattedView = s.FormattedView with { MaxTempGiB = 0 } };
            fixes.Add("formattedView.maxTempGiB");
        }
        if (s.FormatOverrides is null)
        {
            s = s with { FormatOverrides = new Dictionary<string, string>() };
            fixes.Add("formatOverrides");
        }
        if (s.Bookmarks is null || s.Bookmarks.Any(kv => kv.Value is not { IsValid: true }))
        {
            s = s with
            {
                Bookmarks = (s.Bookmarks ?? new Dictionary<string, SavedBookmarks>())
                    .Where(kv => kv.Value is { IsValid: true }).ToDictionary(kv => kv.Key, kv => kv.Value),
            };
            fixes.Add("bookmarks");
        }
        if (!double.IsFinite(s.FormatLineHeight)
            || s.FormatLineHeight is < AppSettings.MinFormatLineHeight or > AppSettings.MaxFormatLineHeight)
        {
            s = s with { FormatLineHeight = AppSettings.DefaultFormatLineHeight };
            fixes.Add("formatLineHeight");
        }
        return (s, fixes.Count == 0 ? null : "Invalid settings reset to defaults: " + string.Join(", ", fixes) + ".");
    }

    /// <summary>Atomic: writes a temp file in the same directory, then moves it over settings.json.</summary>
    public void Save(AppSettings s)
    {
        Directory.CreateDirectory(_directory);
        var temp = Path.Combine(_directory, $"settings.json.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(s, Options));
            File.Move(temp, FilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
