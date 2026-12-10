using System.CommandLine;
using MLogPad.Cli.Output;
using MLogPad.Core.Documents;

namespace MLogPad.Cli.Commands;

/// <summary>A 1-based inclusive line range; <see cref="End"/> null means "to the end".</summary>
internal readonly record struct LineRange(long Start, long? End)
{
    public static bool TryParse(string text, out LineRange range)
    {
        range = default;
        var dash = text.IndexOf('-');
        if (dash < 0)
        {
            if (!TryNumber(text, out var n)) return false;
            range = new LineRange(n, n);
            return true;
        }
        if (!TryNumber(text[..dash], out var start)) return false;
        var rest = text[(dash + 1)..];
        if (rest.Length == 0) { range = new LineRange(start, null); return true; }
        if (!TryNumber(rest, out var end) || end < start) return false;
        range = new LineRange(start, end);
        return true;
    }

    private static bool TryNumber(string s, out long n)
    {
        n = 0;
        return s.Length > 0 && s.All(char.IsAsciiDigit) && long.TryParse(s, out n) && n >= 1;
    }
}

internal static class LinesCommand
{
    public static Command Build(CliConsole console, CommonOptions common)
    {
        var file = new Argument<string>("file") { Description = "The log file." };
        var ranges = new Argument<string[]>("ranges")
        {
            Description = "Line ranges (1-based, inclusive): N, N-M or N- (to the end). No range prints the whole file.",
            Arity = ArgumentArity.ZeroOrMore,
        };
        var cmd = new Command("lines", "Print selected lines of a file.");
        cmd.Arguments.Add(file);
        cmd.Arguments.Add(ranges);
        common.AddTo(cmd);
        cmd.SetAction((pr, ct) => RunAsync(console, common, pr, pr.GetValue(file)!, pr.GetValue(ranges) ?? [], ct));
        return cmd;
    }

    /// <summary>Whole-file view: used by `view <file>` and bare `mlogpad <file>`.</summary>
    public static Command BuildView(CliConsole console, CommonOptions common)
    {
        var file = new Argument<string>("file") { Description = "The log file." };
        var cmd = new Command("view", "View a file (prints it whole until the interactive viewer exists).");
        cmd.Arguments.Add(file);
        common.AddTo(cmd);
        cmd.SetAction((pr, ct) => RunAsync(console, common, pr, pr.GetValue(file)!, [], ct));
        return cmd;
    }

    public static Task<int> RunAsync(CliConsole console, CommonOptions common, ParseResult pr, string path,
        string[] rangeTexts, CancellationToken ct)
    {
        var ranges = new List<LineRange>();
        foreach (var text in rangeTexts)
        {
            if (!LineRange.TryParse(text, out var r))
            {
                console.Error.WriteLine($"mlogpad: invalid line range '{text}' (expected N, N-M or N-)");
                return Task.FromResult(CliApp.ExitError);
            }
            ranges.Add(r);
        }
        if (ranges.Count == 0) ranges.Add(new LineRange(1, null));
        return PrintAsync(console, common, pr, path, ranges, ct);
    }

    private static async Task<int> PrintAsync(CliConsole console, CommonOptions common, ParseResult pr, string path,
        List<LineRange> ranges, CancellationToken ct)
    {
        try
        {
            var options = common.ToDocumentOptions(pr, monitorChanges: false);
            using var doc = LogDocument.Open(path, options);
            await doc.WaitForIndexAsync(ct).ConfigureAwait(false);

            await using var writer = new LineWriter(console.Out);
            long count = doc.LineCount;
            foreach (var range in ranges)
            {
                long last = Math.Min(range.End ?? count, count);
                for (long n = range.Start; n <= last; n++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (writer.PipeClosed) return CliApp.ExitOk;
                    if (!doc.TryGetLine(n - 1, out var line, int.MaxValue)) break;
                    writer.WriteLine(line.Text);
                }
            }
            return CliApp.ExitOk;
        }
        catch (Exception ex)
        {
            return CliApp.Report(console, ex, path);
        }
    }
}
