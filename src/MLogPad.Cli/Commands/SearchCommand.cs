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
        var file = new Argument<string[]>("file")
        {
            Description = "Log files or globs ('-' or none: standard input).",
            Arity = ArgumentArity.ZeroOrMore,
        };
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

        var cmd = new Command("search", "Print the lines of files (or standard input) that match a pattern.");
        cmd.Arguments.Add(pattern);
        cmd.Arguments.Add(file);
        foreach (var o in new Option[] { regex, ignoreCase, word, count, max, context, lineNumbers, nonBacktracking })
            cmd.Options.Add(o);
        common.AddTo(cmd);
        cmd.SetAction((pr, ct) => RunAsync(console, common, pr, pr.GetValue(file) ?? [], new Options(
            pr.GetValue(pattern)!, pr.GetValue(regex), pr.GetValue(ignoreCase), pr.GetValue(word), pr.GetValue(count),
            pr.GetValue(max), pr.GetValue(context), pr.GetValue(lineNumbers), pr.GetValue(nonBacktracking)), ct));
        return cmd;
    }

    private static async Task<int> RunAsync(CliConsole console, CommonOptions common, ParseResult pr,
        IReadOnlyList<string> files, Options o, CancellationToken ct)
    {
        var query = new SearchQuery(o.Pattern, o.Regex ? SearchMode.Regex : SearchMode.Literal,
            MatchCase: !o.IgnoreCase, WholeWord: o.Word, NonBacktracking: o.NonBacktracking);
        TextMatcher matcher;
        try { matcher = TextMatcher.Create(query); } // an unusable pattern is a usage error, even with -m 0
        catch (Exception ex) { return CliApp.Report(console, ex, null); }

        IReadOnlyList<FileArgument> inputs;
        if (files.Count == 0)
        {
            if (!console.IsInputRedirected)
            {
                console.Error.WriteLine("mlogpad: no file given and standard input is not redirected");
                return CliApp.ExitError;
            }
            inputs = [new FileArgument("-", null, true, null)];
        }
        else inputs = FileArguments.Expand(files);

        bool prefixed = inputs.Count > 1;
        long total = 0;
        bool failed = false;
        foreach (var input in inputs)
        {
            ct.ThrowIfCancellationRequested();
            if (console.LineOut.PipeClosed) break; // nobody reads the output any more
            string? display = prefixed ? (input.IsStdin ? "(standard input)" : input.Display) : null;
            if (input.Error is not null)
            {
                console.Error.WriteLine($"mlogpad: {input.Display}: {input.Error}");
                failed = true;
                continue;
            }

            long matches = 0;
            int exit;
            if (input.IsStdin)
            {
                try
                {
                    try
                    {
                        matches = await SearchStdinAsync(console.In, matcher, console.LineOut, o, display, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        await console.LineOut.FlushAsync().ConfigureAwait(false);
                    }
                    exit = CliApp.ExitOk;
                }
                catch (Exception ex) { exit = CliApp.Report(console, ex, input.Display); }
            }
            else
            {
                exit = await DocumentCommand.RunAsync(console, common, pr, input.Path!, monitorChanges: false,
                    async (doc, writer, token) => matches = await SearchAsync(doc, writer, o, query, display, token).ConfigureAwait(false), ct)
                    .ConfigureAwait(false);
            }
            if (exit == CliApp.ExitCancelled) return exit;
            if (exit != CliApp.ExitOk) failed = true;
            total += matches;
        }
        return failed ? CliApp.ExitError : total == 0 ? CliApp.ExitNoMatch : CliApp.ExitOk;
    }

    private static void WriteCount(LineWriter writer, long matches, string? display)
    {
        if (display is not null) writer.Write(display + ":");
        writer.WriteLine(matches.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>Streams the matching lines (each once, in file order) to the printer; returns how many.</summary>
    private static async Task<long> SearchAsync(LogDocument doc, LineWriter writer, Options o, SearchQuery query,
        string? display, CancellationToken ct)
    {
        var printer = new SearchPrinter(writer, doc, o.LineNumbers, o.Context, display);
        long matches = 0, lastLine = -1;

        // Only -m stops the search early; that cancellation is ours and not a Ctrl+C.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (o.Max > 0)
        {
            try
            {
                await foreach (var hit in new SearchEngine().FindAllAsync(doc, query, null, stop.Token).ConfigureAwait(false))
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
        }

        ct.ThrowIfCancellationRequested();
        if (o.Count) WriteCount(writer, matches, display);
        else printer.Finish();
        return matches;
    }

    /// <summary>Same as <see cref="SearchAsync"/> for text read once from a reader; keeps only the last few
    /// lines (for leading context).</summary>
    private static async Task<long> SearchStdinAsync(TextReader input, TextMatcher matcher, LineWriter writer, Options o,
        string? display, CancellationToken ct)
    {
        // The last Context+1 lines, line i at i % capacity. It grows with the lines read (a huge -C
        // costs nothing up front); until full, index i % capacity == i is the next free slot.
        long capacity = (long)o.Context + 1;
        var ring = new List<string>();
        long current = -1, matches = 0;
        var printer = new SearchPrinter(writer, (long line, out string text) =>
        {
            bool ok = line >= 0 && line <= current && line > current - capacity;
            text = ok ? ring[(int)(line % capacity)] : "";
            return ok;
        }, o.LineNumbers, o.Context, display);

        long trailing = 0; // lines still to read after the -m'th match, for its trailing context
        while (o.Max > 0 && await ReadLineAsync(input, ct).ConfigureAwait(false) is { } text)
        {
            current++;
            if (ring.Count < capacity) ring.Add(text);
            else ring[(int)(current % capacity)] = text;
            if (matches >= o.Max)
            {
                printer.NonMatch(current);
                if (--trailing <= 0) break;
            }
            else if (matcher.IsMatch(text))
            {
                matches++;
                if (!o.Count) printer.Match(current);
                trailing = o.Context;
                if (matches >= o.Max && (o.Count || trailing == 0)) break;
            }
            else if (!o.Count) printer.NonMatch(current);
            if (writer.PipeClosed) break;
        }

        // Ctrl+C also ends the writer of a pipe: the end of input then is not a result.
        ct.ThrowIfCancellationRequested();
        if (o.Count) WriteCount(writer, matches, display);
        return matches;
    }

    /// <summary>A console or pipe read does not observe the token (it blocks in the OS until data
    /// arrives), so cancellation abandons the pending read instead of waiting for it.</summary>
    private static ValueTask<string?> ReadLineAsync(TextReader input, CancellationToken ct)
    {
        var read = input.ReadLineAsync(ct);
        return read.IsCompleted ? read : new ValueTask<string?>(read.AsTask().WaitAsync(ct));
    }
}
