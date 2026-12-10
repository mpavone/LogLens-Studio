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
/// <para>Document events and rotation drain requests are only queued by the threads that raise them;
/// one loop handles the queue in order, compares the document with its cursor (content generation and
/// next line index) and prints. It wakes on a signal or at least once per poll interval, so a stale
/// partial line is noticed without new events.</para>
/// <para>Lines are printed only while <see cref="LogDocument.Generation"/> equals the cursor's, read
/// before and after each line, so a line read across a published replacement is not printed at the old
/// position (a replacement the document has not noticed yet can still slip through: see
/// <see cref="LogDocument.Generation"/>).
/// A rotation is held (<see cref="LogDocument.BeforeFollowSwitch"/>) until the loop has printed the
/// old file to its end.</para>
/// </remarks>
internal static class FollowRunner
{
    /// <summary>A trailing line without LF is printed once it has been unchanged this many poll intervals.</summary>
    private const int StalePartialIntervals = 2;

    /// <summary>A document event, or a rotation waiting for the old content to be printed.</summary>
    private readonly record struct Signal(DocumentChangedEventArgs? Change, TaskCompletionSource? Drained);

    public static async Task RunAsync(LogDocument doc, LineWriter writer, TextWriter error, string path,
        long lastLines, TimeSpan pollInterval, CancellationToken ct)
    {
        var signals = Channel.CreateUnbounded<Signal>();
        void OnChanged(object? sender, DocumentChangedEventArgs e) => signals.Writer.TryWrite(new Signal(e, null));
        async Task OnBeforeSwitch(CancellationToken token)
        {
            var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            signals.Writer.TryWrite(new Signal(null, drained));
            await drained.Task.WaitAsync(token).ConfigureAwait(false);
        }

        doc.Changed += OnChanged;
        doc.BeforeFollowSwitch = OnBeforeSwitch;
        try
        {
            doc.Follow = true;
            await doc.WaitForIndexAsync(ct).ConfigureAwait(false);
            var cursor = StartCursor(doc, lastLines, pollInterval * StalePartialIntervals);
            while (!writer.PipeClosed)
            {
                await HandleSignalsAsync(signals.Reader, doc, writer, error, path, cursor, ct).ConfigureAwait(false);
                PrintAvailable(doc, writer, cursor, final: false, ct);
                await writer.FlushAsync().ConfigureAwait(false);
                await WaitAsync(signals.Reader, pollInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Ctrl+C: the normal end of following.
        }
        finally
        {
            doc.BeforeFollowSwitch = null;
            doc.Changed -= OnChanged;
            while (signals.Reader.TryRead(out var signal)) signal.Drained?.TrySetResult(); // never hold a rotation
        }
    }

    /// <summary>The last <paramref name="lastLines"/> lines; a trailing partial line is never skipped
    /// (with -n 0 the cursor starts at it).</summary>
    private static Cursor StartCursor(LogDocument doc, long lastLines, TimeSpan staleAfter)
    {
        while (true)
        {
            long generation = doc.Generation;
            long count = doc.LineCount;
            bool partialLast = count > 0 && doc.TryGetLine(count - 1, out var last, int.MaxValue)
                               && last.NextLineStart <= last.ContentEndOffset;
            if (doc.Generation != generation) continue; // replaced meanwhile: count again
            long firstIncomplete = partialLast ? count - 1 : count;
            return new Cursor(generation, Math.Max(0, Math.Min(count - lastLines, firstIncomplete)), staleAfter);
        }
    }

    /// <summary>Handles the queued signals in order: notices and restarts for replaced content,
    /// and printing the old file to its end before a rotation switches away from it.</summary>
    private static async Task HandleSignalsAsync(ChannelReader<Signal> signals, LogDocument doc, LineWriter writer,
        TextWriter error, string path, Cursor cursor, CancellationToken ct)
    {
        while (signals.TryRead(out var signal))
        {
            if (signal.Drained is { } drained)
            {
                // The switch waits for this: the old content is final, including a trailing partial line.
                if (doc.Generation > cursor.Generation) cursor.Restart(doc.Generation); // its notice is still queued
                PrintAvailable(doc, writer, cursor, final: true, ct);
                await writer.FlushAsync().ConfigureAwait(false);
                drained.TrySetResult();
                continue;
            }

            var e = signal.Change!;
            var notice = e.Kind switch
            {
                DocumentChangeKind.Reloaded => "file truncated",
                DocumentChangeKind.Rotated => "file rotated; following new file",
                _ => null, // growth and indexing are seen through LineCount; Deleted: rotation may follow
            };
            if (notice is null) continue;
            await writer.FlushAsync().ConfigureAwait(false); // lines of the old content come first
            error.WriteLine($"mlogpad: {path}: {notice}");
            if (e.Generation > cursor.Generation) cursor.Restart(e.Generation);
        }
    }

    /// <summary>Prints the cursor's generation from the cursor on. A trailing line without LF is
    /// printed when <paramref name="final"/> or stale.</summary>
    private static void PrintAvailable(LogDocument doc, LineWriter writer, Cursor cursor, bool final, CancellationToken ct)
    {
        while (!writer.PipeClosed)
        {
            ct.ThrowIfCancellationRequested();
            long generation = doc.Generation;
            if (generation != cursor.Generation || cursor.Next >= doc.LineCount) return;
            if (!doc.TryGetLine(cursor.Next, out var line, int.MaxValue)) return;
            if (doc.Generation != generation) return; // the line may be of newer content
            if (line.NextLineStart < 0) return; // end not determinable until indexing catches up
            bool complete = line.NextLineStart > line.ContentEndOffset; // a terminator follows the content
            if (!complete && !final && !cursor.IsStalePartial(line.ContentEndOffset)) return;
            writer.WriteLine(line.Text);
            cursor.Advance();
        }
    }

    /// <summary>Waits for the next signal or the poll interval, whichever comes first.</summary>
    private static async Task WaitAsync(ChannelReader<Signal> signals, TimeSpan pollInterval, CancellationToken ct)
    {
        using var tick = CancellationTokenSource.CreateLinkedTokenSource(ct);
        tick.CancelAfter(pollInterval);
        try
        {
            await signals.WaitToReadAsync(tick.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Poll tick.
        }
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>The content generation being printed, the next line to print in it, and the
    /// partial-line bookkeeping for that line.</summary>
    private sealed class Cursor(long generation, long next, TimeSpan staleAfter)
    {
        private long _partialEnd = -1;
        private long _partialSince;

        public long Generation { get; private set; } = generation;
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

        /// <summary>Content replaced: print <paramref name="newGeneration"/> from its first line.</summary>
        public void Restart(long newGeneration)
        {
            Generation = newGeneration;
            Next = 0;
            _partialEnd = -1;
        }
    }
}
