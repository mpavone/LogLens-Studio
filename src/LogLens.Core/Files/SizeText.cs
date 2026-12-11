using System.Globalization;

namespace LogLens.Core.Files;

/// <summary>File sizes for people.</summary>
public static class SizeText
{
    /// <summary>1024-based units (B, KB, MB, GB, TB); bytes as an integer, larger values with one decimal.</summary>
    public static string Human(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        // Compare what is printed (one decimal): 1048575 bytes is "1.0 MB", not "1024.0 KB".
        while (Math.Round(value, 1, MidpointRounding.AwayFromZero) >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0
            ? $"{bytes.ToString(CultureInfo.InvariantCulture)} B"
            : $"{value.ToString("0.0", CultureInfo.InvariantCulture)} {units[unit]}";
    }
}
