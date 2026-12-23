using LogLens.Core.Files;
using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using LogLens.Cli.Output;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Text;

namespace LogLens.Cli.Commands;

/// <summary>`loglens stats &lt;file&gt;...`: size, line count, encoding, line endings and longest line,
/// all taken from the index (one indexing pass, no further reads).</summary>
internal static class StatsCommand
{
    public static Command Build(CliConsole console, CommonOptions common)
    {
        var file = new Argument<string[]>("file")
        {
            Description = "Log files or globs.",
            Arity = ArgumentArity.OneOrMore,
        };
        var cmd = new Command("stats", "Print statistics (size, lines, encoding, line endings, longest line) of files.");
        cmd.Arguments.Add(file);
        common.AddTo(cmd);
        cmd.SetAction((pr, ct) => RunAsync(console, common, pr, pr.GetValue(file) ?? [], ct));
        return cmd;
    }

    private static async Task<int> RunAsync(CliConsole console, CommonOptions common, ParseResult pr,
        IReadOnlyList<string> files, CancellationToken ct)
    {
        var inputs = FileArguments.Expand(files);
        bool headers = inputs.Count > 1;
        bool failed = false, first = true;
        foreach (var input in inputs)
        {
            ct.ThrowIfCancellationRequested();
            if (console.LineOut.IsStopped) break; // nobody reads the output any more
            if (input.Error is not null || input.IsStdin)
            {
                console.Error.WriteLine($"loglens: {input.Display}: {input.Error ?? "standard input is not supported by stats"}");
                failed = true;
                continue;
            }

            var watch = Stopwatch.StartNew();
            bool wasFirst = first;
            int exit = await DocumentCommand.RunAsync(console, common, pr, input.Path!, monitorChanges: false,
                async (doc, writer, token) =>
                {
                    await doc.WaitForIndexAsync(token).ConfigureAwait(false);
                    watch.Stop();
                    if (!wasFirst) writer.WriteLine("");
                    if (headers) writer.WriteLine($"==> {input.Display} <==");
                    Write(writer, input.Display, input.Path!, doc, watch.ElapsedMilliseconds);
                }, ct).ConfigureAwait(false);
            if (exit == CliApp.ExitCancelled) return exit;
            if (exit != CliApp.ExitOk) failed = true;
            else first = false;
        }
        return failed ? CliApp.ExitError : CliApp.ExitOk;
    }

    private static void Write(LineWriter writer, string display, string path, LogDocument doc, long indexMs)
    {
        var inv = CultureInfo.InvariantCulture;
        var (longestLine, longestBytes) = doc.LongestLine;
        writer.WriteLine($"File: {display}");
        writer.WriteLine($"Size: {doc.ByteLength.ToString(inv)} bytes ({HumanSize(doc.ByteLength)})");
        writer.WriteLine($"Lines: {doc.LineCount.ToString(inv)}");
        writer.WriteLine($"Encoding: {EncodingName(doc.Encoding)}");
        writer.WriteLine($"Line endings: {LineEndings(doc.LfCount, doc.CrLfCount)}");
        writer.WriteLine(doc.LineCount == 0
            ? "Longest line: none"
            : $"Longest line: {longestBytes.ToString(inv)} bytes (line {(longestLine + 1).ToString(inv)})");
        writer.WriteLine($"Format: {FormatName(FormatDetector.Detect(doc, path))}");
        writer.WriteLine($"Indexing time: {indexMs.ToString(inv)} ms");
    }

    internal static string FormatName(FormatDetection d) => d.Format switch
    {
        DocumentFormat.Json => "JSON",
        DocumentFormat.JsonLines => "JSON Lines",
        DocumentFormat.Yaml => "YAML",
        DocumentFormat.Xml => "XML",
        DocumentFormat.Csv => $"CSV ({d.Delimiter})",
        DocumentFormat.Tsv => "TSV",
        _ => "Text",
    };

    /// <summary>1024-based units (see <see cref="SizeText.Human"/>).</summary>
    internal static string HumanSize(long bytes) => SizeText.Human(bytes);

    /// <summary>`lf` counts every LF including those of CRLF pairs.</summary>
    internal static string LineEndings(long lf, long crlf)
    {
        if (lf == 0) return "none";
        if (crlf == 0) return "LF";
        if (crlf == lf) return "CRLF";
        return $"mixed ({(lf - crlf).ToString(CultureInfo.InvariantCulture)} LF, {crlf.ToString(CultureInfo.InvariantCulture)} CRLF)";
    }

    private static string EncodingName(DetectedEncoding e) => e.Kind switch
    {
        TextEncodingKind.Utf8 => "UTF-8",
        TextEncodingKind.Utf8Bom => "UTF-8 (BOM)",
        TextEncodingKind.Utf16LE => "UTF-16 LE",
        TextEncodingKind.Utf16BE => "UTF-16 BE",
        _ => e.Encoding.WebName,
    };
}
