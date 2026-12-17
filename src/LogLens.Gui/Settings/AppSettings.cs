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

/// <summary>The <c>formattedView</c> section of settings.json (shared with the CLI).</summary>
public sealed record FormattedViewSettings
{
    /// <summary>false = the feature is off: no detection, no formatted-view menu items, labels or panels.</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>2 or 4.</summary>
    public int Indent { get; init; } = 2;
    /// <summary>0 = no limit other than the free disk space.</summary>
    public double MaxTempGiB { get; init; }
}
