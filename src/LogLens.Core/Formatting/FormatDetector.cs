using System.Globalization;
using System.Text;
using System.Text.Json;
using LogLens.Core.Csv;
using LogLens.Core.Documents;

namespace LogLens.Core.Formatting;

/// <summary>
/// Classifies a document from its first <see cref="SampleBytes"/> and its file name. Reads through
/// <see cref="ITextDocument.ReadBytes"/> only, so it never waits for the index.
/// </summary>
public static class FormatDetector
{
    public const int SampleBytes = 65536;

    private const int MaxRecords = 100;
    private const double MinAgreement = 0.9;
    private static readonly char[] CsvDelimiters = [',', ';', '\t', '|'];

    private static readonly JsonReaderOptions JsonOptions =
        new() { CommentHandling = JsonCommentHandling.Allow, AllowTrailingCommas = true, MaxDepth = SampleBytes };

    public static FormatDetection Detect(ITextDocument doc, string path)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(path);

        var (sample, truncated) = ReadSample(doc);

        string ext = Path.GetExtension(path).ToLowerInvariant();
        switch (ext)
        {
            case ".yml" or ".yaml":
                return new FormatDetection(DocumentFormat.Yaml);
            case ".csv" or ".tsv":
                return DetectCsv(sample, truncated, ext == ".tsv" ? '\t' : ',', byExtension: true)
                    ?? new FormatDetection(ext == ".tsv" ? DocumentFormat.Tsv : DocumentFormat.Csv,
                        ext == ".tsv" ? '\t' : ',');
        }

        string trimmed = sample.TrimStart();
        if (trimmed.Length > 0)
        {
            if (trimmed[0] is '{' or '[')
            {
                if (IsJson(trimmed)) return new FormatDetection(DocumentFormat.Json);
                if (IsJsonLines(sample, truncated)) return new FormatDetection(DocumentFormat.JsonLines);
            }
            else if (trimmed[0] == '<' && IsXml(trimmed, truncated))
            {
                return new FormatDetection(DocumentFormat.Xml);
            }
        }

        // A .log file is never YAML or CSV/TSV by content: stack traces look like YAML, log lines hold commas.
        if (ext == ".log") return new FormatDetection(DocumentFormat.Text);
        if (IsYaml(sample)) return new FormatDetection(DocumentFormat.Yaml);
        // Content-only CSV/TSV needs 3+ fields (log lines often hold one comma).
        return DetectCsv(sample, truncated, '\0', byExtension: false) ?? new FormatDetection(DocumentFormat.Text);
    }

    private static (string Sample, bool Truncated) ReadSample(ITextDocument doc)
    {
        int length = (int)Math.Min(SampleBytes, Math.Max(0, doc.ByteLength));
        var buffer = new byte[length];
        int read = doc.ReadBytes(0, buffer);
        int skip = Math.Min(doc.Encoding.PreambleLength, read);
        return (doc.Encoding.Encoding.GetString(buffer, skip, read - skip), doc.ByteLength > read);
    }

    /// <summary>The CSV dialect (quote <c>"</c>) of the document's sample. With <paramref name="preferredDelimiter"/>
    /// (View As) the result always has that delimiter, with the detected header flag; without it, the best delimiter
    /// as <see cref="Detect"/> would choose, or null when the sample is not CSV-like.</summary>
    public static CsvDialect? DetectCsvDialect(ITextDocument doc, char? preferredDelimiter)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var (sample, truncated) = ReadSample(doc);
        if (preferredDelimiter is char d)
            return new CsvDialect(d, '"', HasHeaderRow(ParseRecords(sample, d, truncated)));
        var found = DetectCsv(sample, truncated, '\0', byExtension: false);
        return found is null ? null : new CsvDialect(found.Delimiter, '"', found.HasHeader);
    }

    // ---- JSON / JSON Lines ----

    /// <summary>Well-formed as far as the sample goes (a cut-off end is fine); one root value only.</summary>
    private static bool IsJson(string text)
    {
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text), isFinalBlock: false, new JsonReaderState(JsonOptions));
            while (reader.Read()) { }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsCompleteJsonContainer(string line)
    {
        if (line[0] is not ('{' or '[')) return false;
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(line), isFinalBlock: true, new JsonReaderState(JsonOptions));
            while (reader.Read()) { }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsJsonLines(string sample, bool truncated)
    {
        var lines = SampleLines(sample, truncated, MaxRecords);
        if (lines.Count < 2) return false;
        int good = lines.Count(IsCompleteJsonContainer);
        return good >= 2 && good >= MinAgreement * lines.Count;
    }

    /// <summary>Up to <paramref name="max"/> non-empty trimmed lines; a cut-off last line is dropped when truncated.</summary>
    private static List<string> SampleLines(string sample, bool truncated, int max)
    {
        var parts = sample.Split('\n');
        int count = truncated ? parts.Length - 1 : parts.Length;
        var lines = new List<string>();
        for (int i = 0; i < count && lines.Count < max; i++)
        {
            string line = parts[i].Trim();
            if (line.Length > 0) lines.Add(line);
        }
        return lines;
    }

    // ---- XML ----

    /// <summary>Starts with <c>&lt;?xml</c>, <c>&lt;!</c> or <c>&lt;</c> and a name, and is well-formed as far as the
    /// sample goes (unclosed elements are fine), checked by the formatter's own tokenizer: no DTD processing, no entity
    /// lookup. When the sample is the whole file, it must hold an element and not end inside markup.</summary>
    private static bool IsXml(string text, bool truncated)
    {
        // text starts with '<'
        if (text.Length < 2) return truncated;
        if (!(text.StartsWith("<?xml", StringComparison.Ordinal) || text[1] == '!' ||
              char.IsLetter(text[1]) || text[1] is '_' or ':' || text[1] > 0x7F)) return false;

        var tokenizer = new XmlTokenizer(IgnoreTokens.Instance);
        if (!tokenizer.Feed(Encoding.UTF8.GetBytes(text), 0, exactOffsets: true)) return false;
        return truncated || (tokenizer.RootSeen && !tokenizer.InMarkup);
    }

    private sealed class IgnoreTokens : IXmlTokenHandler
    {
        public static readonly IgnoreTokens Instance = new();

        public void Piece(in XmlPiece piece, ReadOnlySpan<byte> bytes)
        {
        }
    }

    // ---- YAML (structural heuristic; plain words are not YAML) ----

    private static bool IsYaml(string sample)
    {
        int structural = 0, other = 0;
        bool first = true, topLevel = false;
        foreach (string raw in sample.Split('\n').Take(MaxRecords * 2))
        {
            string line = raw.TrimEnd();
            if (line.Length == 0 || line.TrimStart().StartsWith('#')) continue;
            if (first && line.TrimEnd() == "---") return true;
            first = false;
            if (char.IsWhiteSpace(line[0])) structural++;
            else if (IsYamlStructural(line)) { structural++; topLevel = true; }
            else other++;
        }
        return other == 0 && topLevel && structural >= 2;
    }

    private static bool IsYamlStructural(string line)
    {
        if (line is "---" or "..." or "-") return true;
        if (line.StartsWith("- ", StringComparison.Ordinal)) return true;
        int colon = line.IndexOf(':');
        if (colon <= 0) return false;
        if (colon + 1 < line.Length && line[colon + 1] != ' ') return false;
        string key = line[..colon].Trim('"', '\'');
        return key.Length > 0 && key.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.');
    }

    // ---- CSV / TSV ----

    private static FormatDetection? DetectCsv(string sample, bool truncated, char preferred, bool byExtension)
    {
        char[] candidates = byExtension && preferred == '\t' ? [preferred] : CsvDelimiters;
        FormatDetection? best = null;
        double bestShare = 0;
        foreach (char d in candidates)
        {
            var records = ParseRecords(sample, d, truncated);
            if (records.Count == 0 || (!byExtension && records.Count < 2)) continue;
            var groups = records.GroupBy(r => r.Count).OrderByDescending(g => g.Count()).First();
            double share = (double)groups.Count() / records.Count;
            if (groups.Key < (byExtension ? 2 : 3) || share < MinAgreement) continue;
            if (share > bestShare)
            {
                bestShare = share;
                best = new FormatDetection(d == '\t' ? DocumentFormat.Tsv : DocumentFormat.Csv, d, HasHeaderRow(records));
            }
        }
        return best;
    }

    private static bool HasHeaderRow(List<List<string>> records)
    {
        if (records.Count < 2) return false;
        if (records[0].Any(IsNumeric)) return false;
        return records[1].Any(IsNumeric);
    }

    private static bool IsNumeric(string field) =>
        double.TryParse(field.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    /// <summary>Quote-aware records (quoted delimiters and line breaks), skipping empty lines; a record cut off
    /// by the end of a truncated sample is dropped.</summary>
    private static List<List<string>> ParseRecords(string s, char delimiter, bool truncated)
    {
        var records = new List<List<string>>();
        var fields = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false, any = false;
        for (int i = 0; i < s.Length && records.Count < MaxRecords; i++)
        {
            char c = s[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < s.Length && s[i + 1] == '"') { field.Append('"'); i++; }
                    else inQuotes = false;
                }
                else field.Append(c);
                continue;
            }
            if (c == '"' && field.Length == 0) { inQuotes = true; any = true; }
            else if (c == delimiter) { fields.Add(field.ToString()); field.Clear(); any = true; }
            else if (c == '\n')
            {
                if (any || field.Length > 0)
                {
                    fields.Add(field.ToString());
                    records.Add(fields);
                }
                fields = [];
                field.Clear();
                any = false;
            }
            else if (c != '\r') { field.Append(c); any = true; }
        }
        if (records.Count < MaxRecords && !truncated && !inQuotes && (any || field.Length > 0))
        {
            fields.Add(field.ToString());
            records.Add(fields);
        }
        return records;
    }
}
