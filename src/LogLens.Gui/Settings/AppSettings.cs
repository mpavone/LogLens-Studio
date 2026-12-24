using LogLens.Core.Settings;

namespace LogLens.Gui.Settings;

/// <summary>User settings persisted as camelCase JSON; unknown properties are ignored.</summary>
public sealed record AppSettings
{
    /// <summary>null = the default font list.</summary>
    public string? FontFamily { get; init; }
    public double FontSize { get; init; } = 13;
    public int TabWidth { get; init; } = 4;
    /// <summary>The read mode files open with: "none" (default) or "detached" (advanced). LogLens never locks files.</summary>
    public string DefaultLockMode { get; init; } = "none";
    public IReadOnlyList<string> RecentFiles { get; init; } = [];
    public FormattedViewSettings FormattedView { get; init; } = new();
    /// <summary>Formats the user chose with View As: full path → <c>DocumentFormat</c> name. Only paths of the recent
    /// files are kept.</summary>
    public IReadOnlyDictionary<string, string> FormatOverrides { get; init; } = new Dictionary<string, string>();
    /// <summary>Bookmarks of the plain view: full path → bookmarks. Only paths of the recent files are kept.</summary>
    public IReadOnlyDictionary<string, SavedBookmarks> Bookmarks { get; init; } = new Dictionary<string, SavedBookmarks>();
    /// <summary>View › Line Numbers: the gutter with line numbers is shown.</summary>
    public bool ShowLineNumbers { get; init; } = true;
    /// <summary>The height of the Format Line panel in pixels, chosen by dragging its top edge; the same in every tab.</summary>
    public double FormatLineHeight { get; init; } = DefaultFormatLineHeight;

    public const double DefaultFormatLineHeight = 220;
    public const double MinFormatLineHeight = 80;
    public const double MaxFormatLineHeight = 4000;
}
