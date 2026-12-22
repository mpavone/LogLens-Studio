using System.Globalization;

namespace LogGen;

public enum LogFormat { Plain, Log4Net, Json, JsonDoc, Jsonl, XmlDoc, Csv, Yaml }

public enum LogLineEnding { Lf, Crlf }

public enum LogEncoding { Utf8, Utf16LE }

/// <summary>What <see cref="LogGenerator"/> writes. Output is fully determined by these values.</summary>
public sealed record LogGenOptions
{
    /// <summary>Records are written until the output reaches this many bytes; the end marker line follows.</summary>
    public long SizeBytes { get; init; } = 10L * 1024 * 1024;
    public LogFormat Format { get; init; } = LogFormat.Log4Net;
    public LogLineEnding LineEnding { get; init; } = LogLineEnding.Lf;
    public LogEncoding Encoding { get; init; } = LogEncoding.Utf8;
    public long Seed { get; init; } = 1;

    /// <summary>Adds a line of <see cref="LogGenerator.LongLineLength"/> characters each time the output crosses a multiple of <see cref="LongLineInterval"/>.</summary>
    public bool LongLines { get; init; }
    public long LongLineInterval { get; init; } = 100L * 1024 * 1024;

    /// <summary>json-doc only: writes the whole document on one line, without a line break at the end.</summary>
    public bool SingleLine { get; init; }

    /// <summary>csv only: the field delimiter (',', ';' or a tab).</summary>
    public char Delimiter { get; init; } = ',';

    /// <summary>Parses "123", "512KB", "10MB", "1.5GB", "1TB" (binary units, case-insensitive).</summary>
    public static long ParseSize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string t = text.Trim().ToUpperInvariant();
        long unit = 1;
        foreach (var (suffix, value) in new[] { ("TB", 1L << 40), ("GB", 1L << 30), ("MB", 1L << 20), ("KB", 1L << 10), ("B", 1L) })
        {
            if (t.EndsWith(suffix, StringComparison.Ordinal))
            {
                unit = value;
                t = t[..^suffix.Length].TrimEnd();
                break;
            }
        }
        if (!double.TryParse(t, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double number) || number < 0)
            throw new FormatException($"Invalid size '{text}'.");
        return (long)Math.Round(number * unit);
    }
}
