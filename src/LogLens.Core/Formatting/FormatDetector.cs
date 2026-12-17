using System.Globalization;
using System.Text;
using System.Text.Json;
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

        int length = (int)Math.Min(SampleBytes, Math.Max(0, doc.ByteLength));
        var buffer = new byte[length];
        int read = doc.ReadBytes(0, buffer);
        int skip = Math.Min(doc.Encoding.PreambleLength, read);
        string sample = doc.Encoding.Encoding.GetString(buffer, skip, read - skip);
        bool truncated = doc.ByteLength > read;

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

    // ---- XML (minimal well-formedness scan; Task 5 may switch to the tokenizer) ----

    private static bool IsXml(string text, bool truncated)
    {
        // text starts with '<'
        if (text.Length < 2) return truncated;
        if (!(text.StartsWith("<?xml", StringComparison.Ordinal) || IsNameStart(text[1])
              || text.StartsWith("<!", StringComparison.Ordinal))) return false;

        var stack = new Stack<string>();
        bool rootDone = false;
        int i = 0, n = text.Length;
        while (i < n)
        {
            if (text[i] != '<')
            {
                int next = text.IndexOf('<', i);
                if (next < 0) next = n;
                if (stack.Count == 0 && !string.IsNullOrWhiteSpace(text.AsSpan(i, next - i).ToString())) return false;
                i = next;
                continue;
            }

            if (Skip(text, ref i, "<!--", "-->", truncated, out bool? r1)) { if (r1 is false) return false; if (r1 is true) return true; continue; }
            if (stack.Count > 0 && Skip(text, ref i, "<![CDATA[", "]]>", truncated, out bool? r2)) { if (r2 is false) return false; if (r2 is true) return true; continue; }
            if (Skip(text, ref i, "<?", "?>", truncated, out bool? r3)) { if (r3 is false) return false; if (r3 is true) return true; continue; }

            if (string.CompareOrdinal(text, i, "<!", 0, 2) == 0)
            {
                int end = SkipDoctype(text, i);
                if (end < 0) return truncated;
                i = end;
                continue;
            }

            if (i + 1 >= n) return truncated;

            if (text[i + 1] == '/')
            {
                int gt = text.IndexOf('>', i);
                if (gt < 0) return truncated;
                string name = text.Substring(i + 2, gt - i - 2).Trim();
                if (stack.Count == 0 || stack.Pop() != name) return false;
                if (stack.Count == 0) rootDone = true;
                i = gt + 1;
                continue;
            }

            if (!IsNameStart(text[i + 1]) || rootDone) return false;
            int j = i + 1;
            while (j < n && IsNameChar(text[j])) j++;
            string tag = text.Substring(i + 1, j - i - 1);
            while (true)
            {
                while (j < n && char.IsWhiteSpace(text[j])) j++;
                if (j >= n) return truncated;
                if (text[j] == '>') { stack.Push(tag); j++; break; }
                if (text[j] == '/')
                {
                    if (j + 1 >= n) return truncated;
                    if (text[j + 1] != '>') return false;
                    if (stack.Count == 0) rootDone = true;
                    j += 2;
                    break;
                }
                if (!IsNameStart(text[j])) return false;
                while (j < n && IsNameChar(text[j])) j++;
                while (j < n && char.IsWhiteSpace(text[j])) j++;
                if (j >= n) return truncated;
                if (text[j] != '=') return false;
                j++;
                while (j < n && char.IsWhiteSpace(text[j])) j++;
                if (j >= n) return truncated;
                if (text[j] is not ('"' or '\'')) return false;
                int q = text.IndexOf(text[j], j + 1);
                if (q < 0) return truncated;
                j = q + 1;
            }
            i = j;
        }
        return true;
    }

    /// <summary>When the text at <paramref name="i"/> starts with <paramref name="open"/>, moves past
    /// <paramref name="close"/> and returns true; <paramref name="verdict"/> is then null (go on), or the
    /// final answer when the construct is not closed within the sample.</summary>
    private static bool Skip(string text, ref int i, string open, string close, bool truncated, out bool? verdict)
    {
        verdict = null;
        if (string.CompareOrdinal(text, i, open, 0, open.Length) != 0) return false;
        int end = text.IndexOf(close, i + open.Length, StringComparison.Ordinal);
        if (end < 0) verdict = truncated;
        else i = end + close.Length;
        return true;
    }

    /// <summary>Index after the closing '&gt;' of a DOCTYPE/declaration (internal subset aware), or -1.</summary>
    private static int SkipDoctype(string text, int i)
    {
        int depth = 0;
        for (int k = i + 2; k < text.Length; k++)
        {
            if (text[k] == '[') depth++;
            else if (text[k] == ']') depth--;
            else if (text[k] == '>' && depth <= 0) return k + 1;
        }
        return -1;
    }

    private static bool IsNameStart(char c) => char.IsLetter(c) || c is '_' or ':';
    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c is '_' or ':' or '-' or '.';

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
