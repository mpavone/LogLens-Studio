using System.CommandLine;
using MLogPad.Cli.Output;
using MLogPad.Core.Documents;
using MLogPad.Core.Search;

namespace MLogPad.Cli.Commands;

/// <summary>`mlogpad search &lt;pattern&gt; &lt;file&gt;`: prints the lines containing a match, grep-style.</summary>
internal static class SearchCommand
{
    private sealed record Options(string Pattern, bool Regex, bool IgnoreCase, bool Word, bool Count, long Max,
        int Context, bool LineNumbers, bool NonBacktracking);

    public static Command Build(CliConsole console, CommonOptions common)
    {
        var pattern = new Argument<string>("pattern") { Description = "Text (or regular expression with -E) to look for." };
        var file = new Argument<string>("file") { Description = "The log file." };
        var regex = new Option<bool>("--regex", "-E") { Description = "Treat the pattern as a regular expression." };
        var ignoreCase = new Option<bool>("--ignore-case", "-i") { Description = "Case-insensitive matching." };
        var word = new Option<bool>("--word", "-w") { Description = "Match whole words only." };
        var count = new Option<bool>("--count", "-c") { Description = "Print only the number of matching lines." };
        var max = new Option<long>("--max", "-m")
        {
            Description = "Stop after N matching lines.",
            DefaultValueFactory = _ => long.MaxValue,
        };
        var context = new Option<int>("--context", "-C") { Description = "Print N lines of context around each matching line." };
        var lineNumbers = new Option<bool>("--line-numbers", "-n") { Description = "Prefix lines with their line number." };
        var nonBacktracking = new Option<bool>("--non-backtracking")
        {
            Description = "Use the non-backtracking regex engine (linear time; no lookarounds or backreferences).",
        };
        max.Validators.Add(r => { if (r.GetValueOrDefault<long>() < 0) r.AddError("--max must be >= 0."); });
        context.Validators.Add(r => { if (r.GetValueOrDefault<int>() < 0) r.AddError("--context must be >= 0."); });

        var cmd = new Command("search", "Print the lines of a file that match a pattern.");
        cmd.Arguments.Add(pattern);
        cmd.Arguments.Add(file);
        foreach (var o in new Option[] { regex, ignoreCase, word, count, max, context, lineNumbers, nonBacktracking })
            cmd.Options.Add(o);
        common.AddTo(cmd);
        cmd.SetAction((pr, ct) => RunAsync(console, common, pr, pr.GetValue(file)!, new Options(
            pr.GetValue(pattern)!, pr.GetValue(regex), pr.GetValue(ignoreCase), pr.GetValue(word), pr.GetValue(count),
            pr.GetValue(max), pr.GetValue(context), pr.GetValue(lineNumbers), pr.GetValue(nonBacktracking)), ct));
        return cmd;
    }

    private static async Task<int> RunAsync(CliConsole console, CommonOptions common, ParseResult pr, string path,
        Options o, CancellationToken ct)
    {
        long matches = 0;
        int exit = await DocumentCommand.RunAsync(console, common, pr, path, monitorChanges: false,
            async (doc, writer, token) => matches = await SearchAsync(doc, writer, o, token).ConfigureAwait(false), ct)
            .ConfigureAwait(false);
        return exit == CliApp.ExitOk && matches == 0 ? CliApp.ExitNoMatch : exit;
    }

    /// <summary>Streams the matching lines (each once, in file order) to the printer; returns how many.</summary>
    private static async Task<long> SearchAsync(LogDocument doc, LineWriter writer, Options o, CancellationToken ct)
    {
        var query = new SearchQuery(o.Pattern, o.Regex ? SearchMode.Regex : SearchMode.Literal,
            MatchCase: !o.IgnoreCase, WholeWord: o.Word, NonBacktracking: o.NonBacktracking);
        var printer = new SearchPrinter(writer, doc, o.LineNumbers, o.Context);
        long matches = 0, lastLine = -1;

        // Only -m stops the search early; that cancellation is ours and not a Ctrl+C.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var hits = o.Max == 0 ? null : new SearchEngine().FindAllAsync(doc, query, null, stop.Token);
        if (hits is null) return 0;
        try
        {
            await foreach (var hit in hits.ConfigureAwait(false))
            {
                if (hit.Line == lastLine) continue; // several hits on one line
                lastLine = hit.Line;
                matches++;
                if (!o.Count) printer.Match(hit.Line);
                if (matches >= o.Max || writer.PipeClosed) { stop.Cancel(); break; }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && stop.IsCancellationRequested)
        {
        }

        ct.ThrowIfCancellationRequested();
        if (o.Count) writer.WriteLine(matches.ToString(System.Globalization.CultureInfo.InvariantCulture));
        else printer.Finish();
        return matches;
    }
}
