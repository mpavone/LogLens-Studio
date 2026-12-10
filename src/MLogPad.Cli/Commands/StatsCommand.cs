using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using MLogPad.Cli.Output;
using MLogPad.Core.Documents;
using MLogPad.Core.Text;

namespace MLogPad.Cli.Commands;

/// <summary>`mlogpad stats &lt;file&gt;...`: size, line count, encoding, line endings and longest line,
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
            if (console.LineOut.PipeClosed) break; // nobody reads the output any more
            if (input.Error is not null || input.IsStdin)
            {
                console.Error.WriteLine($"mlogpad: {input.Display}: {input.Error ?? "standard input is not supported by stats"}");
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
                    Write(writer, input.Display, doc, watch.ElapsedMilliseconds);
                }, ct).ConfigureAwait(false);
            if (exit == CliApp.ExitCancelled) return exit;
            if (exit != CliApp.ExitOk) failed = true;
            else first = false;
        }
        return failed ? CliApp.ExitError : CliApp.ExitOk;
    }

    private static void Write(LineWriter writer, string display, LogDocument doc, long indexMs)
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
        writer.WriteLine($"Indexing time: {indexMs.ToString(inv)} ms");
    }

    /// <summary>1024-based units (B, KB, MB, GB, TB); bytes as an integer, larger values with one decimal.</summary>
    internal static string HumanSize(long bytes)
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
