using System.Text.Json;

namespace LogLens.Core.Settings;

/// <summary>The <c>formattedView</c> section of settings.json (shared by the GUI and the CLI).</summary>
public sealed record FormattedViewSettings
{
    /// <summary>false = the feature is off: no detection, no formatted-view menu items, labels or panels.</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>2 or 4.</summary>
    public int Indent { get; init; } = 2;
    /// <summary>0 = no limit other than the free disk space.</summary>
    public double MaxTempGiB { get; init; }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Reads only the <c>formattedView</c> object of settings.json, case-insensitively. Never throws: a missing or
    /// unreadable file, invalid JSON or a missing object gives the defaults; an indent other than 2 or 4 gives 2.
    /// </summary>
    public static FormattedViewSettings Read(string settingsJsonPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(settingsJsonPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return new();
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (!string.Equals(p.Name, "formattedView", StringComparison.OrdinalIgnoreCase)) continue;
                if (p.Value.ValueKind != JsonValueKind.Object) return new();
                var s = p.Value.Deserialize<FormattedViewSettings>(Options) ?? new();
                if (s.Indent is not (2 or 4)) s = s with { Indent = 2 };
                if (!double.IsFinite(s.MaxTempGiB) || s.MaxTempGiB < 0) s = s with { MaxTempGiB = 0 };
                return s;
            }
            return new();
        }
        catch (Exception)
        {
            return new();
        }
    }
}
