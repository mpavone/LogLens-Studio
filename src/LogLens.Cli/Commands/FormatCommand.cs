using System.CommandLine;
using System.Globalization;
using LogLens.Cli.Output;
using LogLens.Core.Csv;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;

namespace LogLens.Cli.Commands;

/// <summary>`loglens format &lt;file&gt;`: prints a JSON, JSON Lines, XML, YAML, CSV or TSV document formatted, streaming
/// (memory stays bounded on any size), or with --line N the payload of one log line. Ignores the formattedView
/// settings: it is an explicit command.</summary>
internal static class FormatCommand
{
    private const int LineMaxBytes = 64 << 20;   // the payload scan covers PayloadFormatter.MaxScanChars chars
    private const int ChunkBytes = 64 * 1024;
    private const int MaxRecordBytes = 16 << 20;   // the record scanner's own limit
    private const int SampleCellChars = CsvColumns.MaxWidth;   // the widest a width sample can make a column

    public static Command Build(CliConsole console, CommonOptions common)
    {
        var file = new Argument<string>("file") { Description = "The file to format." };
        var asOption = new Option<string?>("--as")
        {
            Description = "Format of the file (default: detected from its name and content).",
        };
        asOption.AcceptOnlyFromAmong("json", "jsonl", "yaml", "xml", "csv", "tsv");
        var indent = new Option<int>("--indent")
        {
            Description = "Spaces per indentation level: 2 or 4.",
            DefaultValueFactory = _ => 2,
        };
        indent.Validators.Add(r =>
        {
            if (r.GetValueOrDefault<int>() is not (2 or 4)) r.AddError("--indent must be 2 or 4");
        });
        var line = new Option<long?>("--line")
        {
            Description = "Format the JSON or XML payload of line N (1-based) instead of the whole file.",
        };
        line.Validators.Add(r =>
        {
            if (r.GetValueOrDefault<long?>() is < 1) r.AddError("--line must be 1 or more");
        });

        var cmd = new Command("format",
            "Print a JSON, JSON Lines, YAML, XML, CSV or TSV file formatted. Exit 3 when the input has format errors (the output is still produced).");
        cmd.Arguments.Add(file);
        cmd.Options.Add(asOption);
        cmd.Options.Add(indent);
        cmd.Options.Add(line);
        common.AddTo(cmd);
        cmd.SetAction((pr, ct) => RunAsync(console, common, pr, pr.GetValue(file)!, pr.GetValue(asOption),
            pr.GetValue(indent), pr.GetValue(line), ct));
        return cmd;
    }

    private static async Task<int> RunAsync(CliConsole console, CommonOptions common, ParseResult pr, string path,
        string? formatName, int indent, long? line, CancellationToken ct)
    {
        int result = CliApp.ExitOk;
        int exit = await DocumentCommand.RunAsync(console, common, pr, path, monitorChanges: false,
            async (doc, _, token) =>
                result = await FormatDocumentAsync(console, doc, path, formatName, indent, line, null, token).ConfigureAwait(false),
            ct).ConfigureAwait(false);
        return exit != CliApp.ExitOk ? exit : result;
    }

    /// <summary>Formats <paramref name="doc"/> to the console's output. Returns the exit code (0, 1 when no format is
    /// found, 2 for a bad --line, 3 when the input had format errors); I/O and cancellation exceptions propagate.</summary>
    internal static async Task<int> FormatDocumentAsync(CliConsole console, LogDocument doc, string path,
        string? formatName, int indent, long? line, IProgress<double>? progress, CancellationToken ct)
    {
        var writer = console.LineOut;
        var options = new FormatOptions(indent);
        try
        {
            if (line is { } n) return await FormatLineAsync(console, doc, path, n, options, ct).ConfigureAwait(false);

            DocumentFormat format;
            char delimiter = ',';
            if (formatName is not null)
            {
                format = formatName switch
                {
                    "json" => DocumentFormat.Json,
                    "jsonl" => DocumentFormat.JsonLines,
                    "yaml" => DocumentFormat.Yaml,
                    "xml" => DocumentFormat.Xml,
                    "tsv" => DocumentFormat.Tsv,
                    _ => DocumentFormat.Csv,
                };
                delimiter = ChosenDelimiter(doc, format);
            }
            else
            {
                var detected = FormatDetector.Detect(doc, path);
                format = detected.Format;
                if (detected.Delimiter != '\0') delimiter = detected.Delimiter;
                if (format == DocumentFormat.Text)
                {
                    // Detection needs the start to parse: a broken file of a known extension is formatted as that
                    // format, so that its errors are reported with their positions.
                    if (FormatOfExtension(path) is not { } named)
                    {
                        console.Error.WriteLine("No format detected; use --as json|jsonl|yaml|xml|csv|tsv");
                        return CliApp.ExitNoMatch;
                    }
                    format = named;
                    delimiter = ChosenDelimiter(doc, format);
                }
            }

            return format switch
            {
                DocumentFormat.Json => await FormatStreamAsync(console, new JsonFormatter(), doc, options, progress, ct).ConfigureAwait(false),
                DocumentFormat.JsonLines => await FormatStreamAsync(console, new JsonLinesFormatter(), doc, options, progress, ct).ConfigureAwait(false),
                DocumentFormat.Xml => await FormatStreamAsync(console, new XmlFormatter(), doc, options, progress, ct).ConfigureAwait(false),
                DocumentFormat.Yaml => await PrintYamlAsync(console, doc, ct).ConfigureAwait(false),
                _ => await PrintCsvAsync(console, doc, delimiter, ct).ConfigureAwait(false),
            };
        }
        catch (OperationCanceledException) when (writer.IsStopped && !ct.IsCancellationRequested)
        {
            return CliApp.ExitOk;   // the reader went away: a normal end
        }
    }

    /// <summary>The format a file name's extension names; null for other extensions.</summary>
    internal static DocumentFormat? FormatOfExtension(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".json" => DocumentFormat.Json,
            ".jsonl" or ".ndjson" => DocumentFormat.JsonLines,
            ".xml" => DocumentFormat.Xml,
            ".yaml" or ".yml" => DocumentFormat.Yaml,
            ".csv" => DocumentFormat.Csv,
            ".tsv" => DocumentFormat.Tsv,
            _ => null,
        };

    /// <summary>The delimiter of a format chosen without detection: a tab for TSV; for CSV the one found (e.g. ';'),
    /// ',' when the file does not look like CSV.</summary>
    private static char ChosenDelimiter(LogDocument doc, DocumentFormat format) => format switch
    {
        DocumentFormat.Tsv => '\t',
        DocumentFormat.Csv => FormatDetector.DetectCsvDialect(doc, null)?.Delimiter ?? ',',
        _ => ',',
    };

    private static async Task<int> FormatStreamAsync(CliConsole console, IStreamFormatter formatter, LogDocument doc,
        FormatOptions options, IProgress<double>? progress, CancellationToken ct)
    {
        var sink = new StdoutFormatSink(console.LineOut);
        await formatter.FormatAsync(doc, sink, options, progress, ct).ConfigureAwait(false);
        foreach (var e in sink.Errors)
            console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{formatter.FormatName} error at line {e.SourceLine + 1}: {e.Message}"));
        if (sink.ErrorCount > sink.Errors.Count)
            console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{formatter.FormatName}: {sink.ErrorCount - sink.Errors.Count} more errors not listed"));
        return sink.ErrorCount > 0 ? CliApp.ExitInvalidInput : CliApp.ExitOk;
    }

    private static async Task<int> FormatLineAsync(CliConsole console, LogDocument doc, string path, long line,
        FormatOptions options, CancellationToken ct)
    {
        await doc.WaitForIndexAsync(ct).ConfigureAwait(false);
        if (line > doc.LineCount)
        {
            console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"loglens: {path}: line {line} is out of range (the file has {doc.LineCount} lines)"));
            return CliApp.ExitError;
        }
        string text = doc.GetLine(line - 1, LineMaxBytes).Text;
        var payload = await Task.Run(() => PayloadFormatter.TryFormat(text, options), ct).ConfigureAwait(false);
        if (payload is null)
        {
            console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"No JSON or XML found on line {line}"));
            return CliApp.ExitInvalidInput;
        }
        var writer = console.LineOut;
        foreach (var l in payload.Lines)
        {
            writer.WriteLine(l);
            if (writer.IsStopped) break;
        }
        return CliApp.ExitOk;
    }

    /// <summary>YAML is not reformatted: the source is printed unchanged and checked for syntax errors meanwhile.</summary>
    private static async Task<int> PrintYamlAsync(CliConsole console, LogDocument doc, CancellationToken ct)
    {
        var writer = console.LineOut;
        using var validation = YamlValidation.Start(doc);
        var enc = doc.Encoding;
        var decoder = enc.Encoding.GetDecoder();
        var bytes = new byte[ChunkBytes - ChunkBytes % Math.Max(1, enc.CodeUnitSize)];
        var chars = new char[enc.Encoding.GetMaxCharCount(bytes.Length)];
        long length = doc.ByteLength;
        for (long offset = enc.PreambleLength; offset < length;)
        {
            ct.ThrowIfCancellationRequested();
            int read = doc.ReadBytes(offset, bytes.AsSpan(0, (int)Math.Min(bytes.Length, length - offset)));
            if (read <= 0) break;
            offset += read;
            int n = decoder.GetChars(bytes, 0, read, chars, 0, flush: offset >= length);
            writer.Write(chars.AsSpan(0, n));
            if (writer.IsStopped) return CliApp.ExitOk;
        }

        await validation.Completion.WaitAsync(ct).ConfigureAwait(false);
        int exit = CliApp.ExitOk;
        var errors = validation.Errors;
        foreach (var e in errors)
            console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"YAML error at line {e.Line + 1}, column {e.Column + 1}: {e.Message}"));
        if (validation.ErrorCount > errors.Count)
            console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"YAML: {validation.ErrorCount - errors.Count} more errors not listed"));
        if (validation.ErrorCount > 0) exit = CliApp.ExitInvalidInput;
        if (validation.StopReason is { } reason)
        {
            console.Error.WriteLine($"YAML: check stopped: {reason}");
            exit = CliApp.ExitInvalidInput;
        }
        return exit;
    }

    /// <summary>CSV / TSV as aligned columns. The record index is the quote-aware record scanner the viewers use (about
    /// 1.25 bytes per record, built while this reads); records are read one at a time, so memory does not grow with the
    /// file except for that index, and output starts once the first 1,000 records (the width sample) are known.</summary>
    private static async Task<int> PrintCsvAsync(CliConsole console, LogDocument doc, char delimiter, CancellationToken ct)
    {
        var writer = console.LineOut;
        using var index = CsvRecordIndex.Start(doc, new CsvDialect(delimiter, '"'));
        var complete = index.WaitForCompleteAsync(ct);

        CsvRecord Read(long i, int maxCellChars = int.MaxValue) =>
            CsvRecordReader.Read(doc, index, i, maxCellChars, maxRecordBytes: MaxRecordBytes);

        // The width sample: wait for 1,000 records or the end of the index. A width never exceeds SampleCellChars, so
        // the sample keeps no more of a cell (its records are read again, whole, to be printed).
        while (index.RecordCount < CsvColumnsWriter.SampleRecords && !complete.IsCompleted)
            await Task.Delay(1, ct).ConfigureAwait(false);
        var sample = new List<CsvRecord>();
        for (long i = 0; i < Math.Min(index.RecordCount, CsvColumnsWriter.SampleRecords); i++) sample.Add(Read(i, SampleCellChars));
        var columns = new CsvColumnsWriter(writer, CsvColumnsWriter.ChooseWidths(sample));
        sample.Clear();

        var cut = new List<long>();   // start offsets of the records cut at MaxRecordBytes (each one is that long)
        long next = 0;
        while (true)
        {
            bool finished = complete.IsCompleted;
            long count = index.RecordCount;
            if (next >= count)
            {
                if (finished) break;
                await Task.Delay(1, ct).ConfigureAwait(false);
                continue;
            }
            for (; next < count; next++)
            {
                ct.ThrowIfCancellationRequested();
                var record = Read(next);
                if (record.Truncated) cut.Add(index.RecordStart(next));
                columns.WriteRow(record.Cells);
                if (writer.IsStopped) return CliApp.ExitOk;
            }
        }
        await complete.ConfigureAwait(false);
        if (cut.Count == 0) return CliApp.ExitOk;
        await doc.WaitForIndexAsync(ct).ConfigureAwait(false);   // the line of each cut record
        foreach (long start in cut)
            console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"CSV record at line {doc.LineAtOffset(Math.Max(start, doc.Encoding.PreambleLength)) + 1} was longer than {MaxRecordBytes >> 20} MiB and was cut"));
        return CliApp.ExitInvalidInput;
    }
}
