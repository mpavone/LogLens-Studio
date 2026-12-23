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
}
