using System.CommandLine;
using MLogPad.Cli.Output;
using MLogPad.Core.Documents;

namespace MLogPad.Cli.Commands;

/// <summary>`mlogpad head` and `mlogpad tail`: the first or last N lines of a file.</summary>
internal static class HeadTailCommand
{
    public const long DefaultCount = 10;
    public const int DefaultPollMs = 500;

    public static Command Build(CliConsole console, CommonOptions common, bool tail)
    {
        var name = tail ? "tail" : "head";
        var file = new Argument<string>("file") { Description = "The log file." };
        var count = new Option<string>("-n", "--lines")
        {
            Description = $"Number of lines to print (default {DefaultCount}; 0 prints nothing).",
            DefaultValueFactory = _ => DefaultCount.ToString(),
        };
        var cmd = new Command(name, tail ? "Print the last lines of a file." : "Print the first lines of a file.");
        cmd.Arguments.Add(file);
        cmd.Options.Add(count);
        common.AddTo(cmd);
        if (!tail)
        {
            cmd.SetAction((pr, ct) => RunAsync(console, common, pr, pr.GetValue(file)!, pr.GetValue(count)!, tail: false, ct));
            return cmd;
        }

        var follow = new Option<bool>("-f", "--follow")
        {
            Description = "Keep printing lines as the file grows; follows rotation and truncation. Ctrl+C ends it.",
        };
        var pollInterval = new Option<int>("--poll-interval")
        {
            Description = "Milliseconds between checks of the file while following.",
            DefaultValueFactory = _ => DefaultPollMs,
            Hidden = true,
        };
        pollInterval.Validators.Add(r =>
        {
            if (r.GetValueOrDefault<int>() <= 0) r.AddError("--poll-interval must be a positive number of milliseconds.");
        });
        cmd.Options.Add(follow);
        cmd.Options.Add(pollInterval);
        cmd.SetAction((pr, ct) => pr.GetValue(follow)
            ? FollowAsync(console, common, pr, pr.GetValue(file)!, pr.GetValue(count)!,
                TimeSpan.FromMilliseconds(pr.GetValue(pollInterval)), ct)
            : RunAsync(console, common, pr, pr.GetValue(file)!, pr.GetValue(count)!, tail: true, ct));
        return cmd;
    }

    private static Task<int> FollowAsync(CliConsole console, CommonOptions common, ParseResult pr, string path,
        string countText, TimeSpan pollInterval, CancellationToken ct)
    {
        if (!TryParseCount(console, countText, out var n)) return Task.FromResult(CliApp.ExitError);
        return DocumentCommand.RunAsync(console, common, pr, path, monitorChanges: true,
            (doc, writer, token) => FollowRunner.RunAsync(doc, writer, console.Error, path, n, pollInterval, token),
            ct, pollInterval);
    }

    private static bool TryParseCount(CliConsole console, string countText, out long n)
    {
        if (long.TryParse(countText, out n) && n >= 0) return true;
        console.Error.WriteLine($"mlogpad: invalid line count '{countText}' (expected a number >= 0)");
        return false;
    }

    public static Task<int> RunAsync(CliConsole console, CommonOptions common, ParseResult pr, string path,
        string countText, bool tail, CancellationToken ct)
    {
        if (!TryParseCount(console, countText, out var n)) return Task.FromResult(CliApp.ExitError);
        return PrintAsync(console, common, pr, path, n, tail, ct);
    }

    private static Task<int> PrintAsync(CliConsole console, CommonOptions common, ParseResult pr, string path,
        long n, bool tail, CancellationToken ct)
    {
        return DocumentCommand.RunAsync(console, common, pr, path, monitorChanges: false, (doc, writer, token) =>
        {
            if (n == 0) return Task.CompletedTask;
            return tail ? PrintTailAsync(doc, writer, n, token) : PrintHeadAsync(doc, writer, n, token);
        }, ct);
    }

    /// <summary>Walks from the start of the file without waiting for the index.</summary>
    private static async Task PrintHeadAsync(LogDocument doc, LineWriter writer, long n, CancellationToken ct)
    {
        long offset = doc.FindNextLineStart(0); // skips the BOM; = ByteLength for an empty file
        for (long printed = 0; printed < n && offset >= 0 && offset < doc.ByteLength; printed++)
        {
            ct.ThrowIfCancellationRequested();
            if (writer.PipeClosed) return;
            var line = doc.ReadLineAt(offset, int.MaxValue);
            writer.WriteLine(line.Text);
            long next = line.NextLineStart;
            if (next < 0)
            {
                // End not determinable yet: let indexing catch up, then ask again.
                await doc.WaitForIndexAsync(ct).ConfigureAwait(false);
                next = doc.FindNextLineStart(offset + 1);
            }
            offset = next;
        }
    }

    private static async Task PrintTailAsync(LogDocument doc, LineWriter writer, long n, CancellationToken ct)
    {
        await doc.WaitForIndexAsync(ct).ConfigureAwait(false);
        long count = doc.LineCount;
        for (long i = Math.Max(0, count - n); i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (writer.PipeClosed) return;
            if (!doc.TryGetLine(i, out var line, int.MaxValue)) break;
            writer.WriteLine(line.Text);
        }
    }
}
