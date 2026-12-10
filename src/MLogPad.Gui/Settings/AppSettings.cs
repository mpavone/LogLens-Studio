namespace MLogPad.Gui.Settings;

/// <summary>User settings persisted as camelCase JSON; unknown properties are ignored.</summary>
public sealed record AppSettings
{
    /// <summary>null = the default font list.</summary>
    public string? FontFamily { get; init; }
    public double FontSize { get; init; } = 13;
    public int TabWidth { get; init; } = 4;
    /// <summary>The read mode files open with: "none" (default) or "detached" (advanced). MLogPad never locks files.</summary>
    public string DefaultLockMode { get; init; } = "none";
    public IReadOnlyList<string> RecentFiles { get; init; } = [];
}
