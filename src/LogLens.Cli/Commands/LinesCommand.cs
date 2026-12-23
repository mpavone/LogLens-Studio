using System.CommandLine;
using LogLens.Cli.Output;
using LogLens.Cli.Tui;
using LogLens.Core.Documents;
using LogLens.Core.Settings;

namespace LogLens.Cli.Commands;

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

    /// <summary>`view <file>` and bare `loglens <file>`: the terminal viewer when stdin and stdout are a terminal
    /// (<see cref="CliConsole.IsInteractive"/>); otherwise the whole file is printed, as `lines` does (pipes keep
    /// working: `loglens app.log | grep x`).</summary>
    public static Command BuildView(CliConsole console, CommonOptions common)
    {
        var file = new Argument<string>("file") { Description = "The log file." };
        var lineNumbers = new Option<bool>("--line-numbers", "-N")
        {
            Description = "Show line numbers in the viewer (# toggles them).",
        };
        var pretty = new Option<bool>("--pretty", "-P")
        {
            Description = "Open the formatted view (JSON, JSON Lines, XML, YAML; P toggles it).",
        };
        var cmd = new Command("view", "View a file in the interactive viewer (prints it when output is not a terminal).");
        cmd.Arguments.Add(file);
        cmd.Options.Add(lineNumbers);
        cmd.Options.Add(pretty);
        common.AddTo(cmd);
        cmd.SetAction((pr, ct) =>
        {
            var path = pr.GetValue(file)!;
            if (!console.IsInteractive) return RunAsync(console, common, pr, path, [], ct);
            LogDocumentOptions options;
            try
            {
                options = common.ToDocumentOptions(pr, monitorChanges: true);   // follow, deleted / modified notices
            }
            catch (Exception ex)
            {
                return Task.FromResult(CliApp.Report(console, ex, path));
            }
            var formattedView = FormattedViewSettings.Read(Path.Combine(ConfigDirectory.Resolve(), "settings.json"));
            return Task.FromResult(TuiViewer.Run(console, options, path, pr.GetValue(lineNumbers), app: null,
                formattedView, pr.GetValue(pretty)));
        });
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
                console.Error.WriteLine($"loglens: invalid line range '{text}' (expected N, N-M or N-)");
                return Task.FromResult(CliApp.ExitError);
            }
            ranges.Add(r);
        }
        if (ranges.Count == 0) ranges.Add(new LineRange(1, null));
        return PrintAsync(console, common, pr, path, ranges, ct);
    }

    private static Task<int> PrintAsync(CliConsole console, CommonOptions common, ParseResult pr, string path,
        List<LineRange> ranges, CancellationToken ct)
    {
        return DocumentCommand.RunAsync(console, common, pr, path, monitorChanges: false, async (doc, writer, token) =>
        {
            await doc.WaitForIndexAsync(token).ConfigureAwait(false);
            long count = doc.LineCount;
            foreach (var range in ranges)
            {
                long last = Math.Min(range.End ?? count, count);
                if (range.Start > last) continue;
                // Bulk read: TryGetLine per line costs a cache lookup and a string each (7x slower on 1 GB).
                LineStreamer.ReadLines(doc, range.Start - 1, last - range.Start + 1, (_, text) =>
                {
                    writer.WriteLine(text);
                    return !writer.IsStopped;
                }, token);
                if (writer.IsStopped) return;
            }
        }, ct);
    }
}
