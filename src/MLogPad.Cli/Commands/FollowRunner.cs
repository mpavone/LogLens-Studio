using System.Diagnostics;
using System.Threading.Channels;
using MLogPad.Cli.Output;
using MLogPad.Core.Documents;

namespace MLogPad.Cli.Commands;

/// <summary>
/// `tail -f`: prints the last N lines, then every new complete line exactly once, in order,
/// following truncation and rotation until cancelled (cancellation is the normal end).
/// </summary>
/// <remarks>
/// Document events are only queued by the event thread; one loop drains the queue, compares the
/// document with its cursor (the next line index to print) and prints. It wakes on an event or
/// at least once per poll interval, so a stale partial line is noticed without new events.
/// </remarks>
internal static class FollowRunner
{
    /// <summary>A trailing line without LF is printed once it has been unchanged this many poll intervals.</summary>
    private const int StalePartialIntervals = 2;

    public static async Task RunAsync(LogDocument doc, LineWriter writer, TextWriter error, string path,
        long lastLines, TimeSpan pollInterval, CancellationToken ct)
    {
        var events = Channel.CreateUnbounded<DocumentChangeKind>();
        void OnChanged(object? sender, DocumentChangedEventArgs e) => events.Writer.TryWrite(e.Kind);
        doc.Changed += OnChanged; // before reading LineCount: no reload can slip between the two
        try
        {
            doc.Follow = true;
            await doc.WaitForIndexAsync(ct).ConfigureAwait(false);
            var cursor = new Cursor(Math.Max(0, doc.LineCount - lastLines), pollInterval * StalePartialIntervals);
            while (!writer.PipeClosed)
            {
                if (await DrainEventsAsync(events.Reader, doc, writer, error, path).ConfigureAwait(false))
                    cursor.Restart();
                PrintAvailable(doc, writer, cursor, ct);
                await writer.FlushAsync().ConfigureAwait(false);
                await WaitAsync(events.Reader, pollInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Ctrl+C: the normal end of following.
        }
        finally
        {
            doc.Changed -= OnChanged;
        }
    }

    /// <summary>Handles queued events in order; true when the content was replaced (truncation,
    /// rewrite or rotation) and printing restarts at the first line.</summary>
    private static async Task<bool> DrainEventsAsync(ChannelReader<DocumentChangeKind> events, LogDocument doc,
        LineWriter writer, TextWriter error, string path)
    {
        bool restart = false;
        while (events.TryRead(out var kind))
        {
            var notice = kind switch
            {
                DocumentChangeKind.Reloaded => "file truncated",
                DocumentChangeKind.Rotated => "file rotated; following new file",
                _ => null, // growth and indexing are seen through LineCount; Deleted: rotation may follow
            };
            if (notice is null) continue;
            await writer.FlushAsync().ConfigureAwait(false); // lines of the old content come first
            error.WriteLine($"mlogpad: {path}: {notice}");
            restart = true;
        }
        if (restart)
        {
            // The event is posted just before the new content's index is published, both inside one
            // change check; checks never overlap, so once another check completes it is published.
            await doc.CheckForChangesAsync().ConfigureAwait(false);
        }
        return restart;
    }

    private static void PrintAvailable(LogDocument doc, LineWriter writer, Cursor cursor, CancellationToken ct)
    {
        while (cursor.Next < doc.LineCount && !writer.PipeClosed)
        {
            ct.ThrowIfCancellationRequested();
            if (!doc.TryGetLine(cursor.Next, out var line, int.MaxValue)) return; // content just replaced
            if (line.NextLineStart < 0) return; // end not determinable until indexing catches up
            bool complete = line.NextLineStart > line.ContentEndOffset; // a terminator follows the content
            if (!complete && !cursor.IsStalePartial(line.ContentEndOffset)) return;
            writer.WriteLine(line.Text);
            cursor.Advance();
        }
    }

    /// <summary>Waits for the next event or the poll interval, whichever comes first.</summary>
    private static async Task WaitAsync(ChannelReader<DocumentChangeKind> events, TimeSpan pollInterval, CancellationToken ct)
    {
        using var tick = CancellationTokenSource.CreateLinkedTokenSource(ct);
        tick.CancelAfter(pollInterval);
        try
        {
            await events.WaitToReadAsync(tick.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Poll tick.
        }
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>The next line to print and the partial-line bookkeeping for it.</summary>
    private sealed class Cursor(long next, TimeSpan staleAfter)
    {
        private long _partialEnd = -1;
        private long _partialSince;

        public long Next { get; private set; } = next;

        /// <summary>Line <see cref="Next"/> has no LF yet and ends at <paramref name="contentEnd"/>:
        /// true once it has kept that end for <c>staleAfter</c>. Printing it then moves past the line,
        /// so bytes later appended to it are never printed.</summary>
        public bool IsStalePartial(long contentEnd)
        {
            if (contentEnd != _partialEnd)
            {
                _partialEnd = contentEnd;
                _partialSince = Stopwatch.GetTimestamp();
                return false;
            }
            return Stopwatch.GetElapsedTime(_partialSince) >= staleAfter;
        }

        public void Advance()
        {
            Next++;
            _partialEnd = -1;
        }

        public void Restart()
        {
            Next = 0;
            _partialEnd = -1;
        }
    }
}
