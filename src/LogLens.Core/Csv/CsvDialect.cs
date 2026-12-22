namespace LogLens.Core.Csv;

/// <summary>
/// How a delimited text file is split: the field delimiter, the quote character (<see cref="NoQuote"/> when quotes
/// are plain text) and whether the first record is a header.
/// </summary>
public sealed record CsvDialect(char Delimiter, char Quote = '"', bool HasHeader = false)
{
    /// <summary>The <see cref="Quote"/> value that turns quoting off: every quote is a literal character.</summary>
    public const char NoQuote = '\0';
}
