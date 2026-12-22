namespace LogLens.Core.Formatting;

/// <summary>The structured format a document was recognised as; <see cref="Text"/> means none.</summary>
public enum DocumentFormat { Text, Json, JsonLines, Yaml, Xml, Csv, Tsv }

/// <summary>Result of <see cref="FormatDetector.Detect"/>; Delimiter and HasHeader apply to Csv/Tsv only.</summary>
public sealed record FormatDetection(DocumentFormat Format, char Delimiter = '\0', bool HasHeader = false);
