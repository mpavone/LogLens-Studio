using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using LogLens.Cli.Tests.TestSupport;
using LogLens.Cli.Tui;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;

namespace LogLens.Cli.Tests.Tui;

/// <summary><see cref="FormattedViewState"/> on its own: the test thread is its UI thread and runs what it posts.</summary>
public class FormattedViewStateTests
{
    /// <summary>The posted actions, run by <see cref="PumpUntil"/> on the test thread.</summary>
    private sealed class UiQueue
    {
        private readonly BlockingCollection<Action> _actions = [];

        public void Post(Action action) => _actions.Add(action);

        public void PumpUntil(Func<bool> done, string what, long targetMs = 3000)
        {
            var clock = Stopwatch.StartNew();
            long budget = TimeBudget.Ms(targetMs);
            while (!done())
            {
                if (clock.ElapsedMilliseconds > budget) throw new TimeoutException($"Timed out waiting for {what}");
                if (_actions.TryTake(out var action, 20)) action();
            }
        }

        /// <summary>Runs what is posted for <paramref name="ms"/> milliseconds.</summary>
        public void PumpFor(int ms)
        {
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < ms)
                if (_actions.TryTake(out var action, 20)) action();
        }
    }

    /// <summary>The copy's text file; while <see cref="Hold"/> its writes are kept back (the copy does not see them).</summary>
    private sealed class HoldingStream(Stream inner) : Stream
    {
        private readonly object _gate = new();
        private readonly MemoryStream _held = new();
        private bool _hold;

        public bool Hold
        {
            set
            {
                lock (_gate)
                {
                    if (_hold == value) return;
                    _hold = value;
                    if (value) return;
                    inner.Write(_held.GetBuffer(), 0, (int)_held.Length);
                    inner.Flush();
                    _held.SetLength(0);
                }
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_gate)
            {
                if (_hold) _held.Write(buffer, offset, count);
                else inner.Write(buffer, offset, count);
            }
        }

        public override void Flush()
        {
            lock (_gate)
                if (!_hold) inner.Flush();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>Writes three lines, waits for <see cref="WriteError"/>, writes an error line, reports progress (the
    /// session raises Changed), waits for <see cref="End"/>.</summary>
    private sealed class StepFormatter : IStreamFormatter
    {
        public TaskCompletionSource WriteError { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string FormatName => "JSON";

        public async Task FormatAsync(ITextDocument source, IFormatSink sink, FormatOptions options, IProgress<double>? progress,
            CancellationToken ct)
        {
            for (int i = 0; i < 3; i++) sink.WriteLine(Encoding.UTF8.GetBytes("line " + i), 0, i);
            await WriteError.Task.WaitAsync(ct).ConfigureAwait(false);
            sink.WriteError(new FormatError(1, 10, "bad"), FormatName);
            progress?.Report(0.5);
            await End.Task.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>I2: a scan that finds nothing new while the copy's error line and the session's end arrive during it
    /// must search again (no later event will come: the session is complete and the copy no longer grows).</summary>
    [Fact]
    public async Task ErrorScan_ErrorLineArrivesDuringAScanThatFoundNothing_IsFoundWhenItEnds()
    {
        var ct = TestContext.Current.CancellationToken;
        string path = Path.Combine(Path.GetTempPath(), "loglens-test-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, "{\"a\":1}\n", new UTF8Encoding(false));
        var doc = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = false });
        HoldingStream? text = null;
        var formatter = new StepFormatter();
        FormattingSession? session = null;
        ViewerModel? source = null, shown = null;
        FormattedViewState? state = null;
        try
        {
            await doc.WaitForIndexAsync(ct);
            session = FormattingSession.Start(doc, new FormatDetection(DocumentFormat.Json), new FormatOptions(),
                new FormattingLimits(), _ => long.MaxValue,
                (copy, records) => new FormattedCopyWriter(
                    () => text = new HoldingStream(new FileStream(copy, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)),
                    () => new FileStream(copy + ".depth", FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
                    () => new FileStream(copy + ".offsets", FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
                    records, copy + ".offsets"),
                () => formatter);
            var s = session;
            source = new ViewerModel(doc, 10, 80);
            shown = new ViewerModel(session.Copy, 10, 80);
            var ui = new UiQueue();
            var st = FormattedViewState.ForSession(DocumentFormat.Json, session, source, shown, ui.Post);
            state = st;
            var searched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int scans = 0;
            st.AfterErrorSearch = () =>
            {
                if (Interlocked.Increment(ref scans) != 1) return Task.CompletedTask;
                searched.TrySetResult();
                return release.Task;   // the first scan has searched (and found nothing), and waits
            };
            shown.Changed += (_, _) => ui.Post(st.OnShownChanged);   // as the window: the copy grew
            st.Start();   // the test thread is the UI thread

            ui.PumpUntil(() => s.Copy.LineCount >= 3, "the first lines in the copy");
            text!.Hold = true;   // the copy does not see the error line yet
            formatter.WriteError.TrySetResult();
            ui.PumpUntil(() => searched.Task.IsCompleted, "a scan for the counted error");
            Assert.Equal(1, s.ErrorCount);

            text.Hold = false;   // now it does: the copy grows while the scan runs …
            formatter.End.TrySetResult();   // … and the session completes
            ui.PumpUntil(() => s.IsComplete && s.Copy.LineCount >= 4, "the error line in the copy, the session complete");
            ui.PumpFor(300);   // their updates arrive while the scan still runs

            release.TrySetResult();
            ui.PumpUntil(() => st.Shown.ErrorLines is { Count: 1 }, "the error line marked");
            Assert.StartsWith("⚠ ", s.Copy.GetLine(st.Shown.ErrorLines!.Single()).Text, StringComparison.Ordinal);
        }
        finally
        {
            formatter.WriteError.TrySetResult();
            formatter.End.TrySetResult();
            if (text is not null) text.Hold = false;
            state?.Detach();
            shown?.Dispose();
            if (state is not null) await state.DisposeSessionAsync(keepForReuse: false);
            else if (session is not null) await session.DisposeAsync(keepForReuse: false);
            source?.Dispose();
            doc.Dispose();
            File.Delete(path);
        }
    }
}
