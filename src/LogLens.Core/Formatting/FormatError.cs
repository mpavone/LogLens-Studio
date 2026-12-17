using System.Globalization;

namespace LogLens.Core.Formatting;

/// <summary>A syntax error met while formatting. <see cref="SourceLine"/> is 0-based.</summary>
public sealed record FormatError(long SourceLine, long SourceOffset, string Message)
{
    /// <summary>The line written into the formatted copy, e.g. <c>⚠ JSON error at line 1, byte 5,321,004: unexpected '}'</c>.</summary>
    public string ToLineText(string formatName) =>
        string.Create(CultureInfo.InvariantCulture,
            $"⚠ {formatName} error at line {SourceLine + 1:N0}, byte {SourceOffset:N0}: {Message}");
}
