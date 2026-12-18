namespace LogLens.Core.Csv;

/// <summary>One decoded field. <see cref="Text"/> is unescaped (CR/LF inside a quoted field stay in it);
/// <see cref="Truncated"/> when it was cut at the cell limit; <see cref="HasLineBreak"/> when it holds CR or LF.</summary>
public sealed record CsvCell(string Text, bool Truncated, bool HasLineBreak);

/// <summary>One decoded record. <see cref="Truncated"/> when it was longer than the record byte limit and the cells
/// come from its first part only.</summary>
public sealed record CsvRecord(long Record, IReadOnlyList<CsvCell> Cells, bool Malformed, bool Truncated);
