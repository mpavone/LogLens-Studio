using System.Collections.Concurrent;
using System.Text;
using LogLens.Core.Documents;
using LogLens.Core.IO;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests;

public class LogDocumentChangeTests
{
    private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(5);
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<LogDocument> OpenIndexed(string path, LogDocumentOptions options)
    {
        var doc = LogDocument.Open(path, options);
        await doc.WaitForIndexAsync(Ct);
        return doc;
    }

    /// <summary>Records Changed events; lets a test await the first event of a kind.</summary>
    private sealed class EventLog
    {
        private readonly ConcurrentDictionary<DocumentChangeKind, TaskCompletionSource<DocumentChangedEventArgs>> _first = new();

        public EventLog(LogDocument doc) => doc.Changed += (_, e) => Slot(e.Kind).TrySetResult(e);

        public Task<DocumentChangedEventArgs> WaitFor(DocumentChangeKind kind, TimeSpan? timeout = null) =>
            Slot(kind).Task.WaitAsync(timeout ?? EventTimeout, Ct);

        private TaskCompletionSource<DocumentChangedEventArgs> Slot(DocumentChangeKind kind) =>
            _first.GetOrAdd(kind, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    [Fact]
    public async Task Append_ExtendsIndex()
    {
        using var f = TempFile.WithText("a\nb\n");
        using var doc = await OpenIndexed(f.Path, Manual);
        var events = new EventLog(doc);

        f.AppendText("c\n");
        await doc.CheckForChangesAsync();
        var e = await events.WaitFor(DocumentChangeKind.Appended);
        await doc.WaitForIndexAsync(Ct);

        Assert.Equal(4, e.OldLength);
        Assert.Equal(6, e.NewLength);
        Assert.Equal(3, doc.LineCount);
        Assert.Equal("c", doc.GetLine(2).Text);
        Assert.True(doc.IsIndexComplete);
    }

    [Fact]
    public async Task Append_ToUnterminatedLastLine_ExtendsIt()
    {
        using var f = TempFile.WithText("a\nb");
        using var doc = await OpenIndexed(f.Path, Manual);
        Assert.Equal("b", doc.GetLine(1).Text); // caches the (short) last block

        f.AppendText("cd");
        await doc.CheckForChangesAsync();
        await doc.WaitForIndexAsync(Ct);

        Assert.Equal(2, doc.LineCount);
        Assert.Equal("bcd", doc.GetLine(1).Text);
    }

    [Fact]
    public async Task Truncate_Reloads()
    {
        using var f = TempFile.WithText("one\ntwo\nthree\n");
        using var doc = await OpenIndexed(f.Path, Manual);
        var events = new EventLog(doc);

        f.Truncate(4);
        await doc.CheckForChangesAsync();
        await events.WaitFor(DocumentChangeKind.Reloaded);
        await doc.WaitForIndexAsync(Ct);

        Assert.Equal(1, doc.LineCount);
        Assert.Equal("one", doc.GetLine(0).Text);
        Assert.Equal(4, doc.ByteLength);
        Assert.True(doc.IsIndexComplete);
    }

    [Fact]
    public async Task Rotation_WithFollow_SwitchesFile()
    {
        using var f = TempFile.WithText("old 1\nold 2\n");
        string moved = f.Path + ".1";
        try
        {
            using var doc = await OpenIndexed(f.Path, Manual);
            doc.Follow = true;
            var events = new EventLog(doc);

            File.Move(f.Path, moved);
            File.WriteAllText(f.Path, "fresh\n");
            await doc.CheckForChangesAsync();
            await events.WaitFor(DocumentChangeKind.Rotated);
            await doc.WaitForIndexAsync(Ct);

            Assert.False(doc.IsDeleted);
            Assert.Equal(1, doc.LineCount);
            Assert.Equal("fresh", doc.GetLine(0).Text);
            Assert.Equal(6, doc.ByteLength);

            // The new file is now the monitored one.
            f.AppendText("more\n");
            await doc.CheckForChangesAsync();
            await events.WaitFor(DocumentChangeKind.Appended);
            await doc.WaitForIndexAsync(Ct);
            Assert.Equal("more", doc.GetLine(1).Text);
        }
        finally
        {
            File.Delete(moved);
        }
    }

    [Fact]
    public async Task Rotation_WithFollow_OldFileGrowthIndexedBeforeSwitch()
    {
        using var f = TempFile.WithText("old 1\n");
        string moved = f.Path + ".1";
        try
        {
            using var doc = await OpenIndexed(f.Path, Manual);
            doc.Follow = true;
            var seen = new ConcurrentQueue<DocumentChangedEventArgs>();
            doc.Changed += (_, e) => seen.Enqueue(e);
            var events = new EventLog(doc);
            List<string>? atSwitch = null;
            long generationAtSwitch = -1;
            doc.BeforeFollowSwitch = _ =>
            {
                generationAtSwitch = doc.Generation;
                atSwitch = [.. Enumerable.Range(0, (int)doc.LineCount).Select(i => doc.GetLine(i).Text)];
                return Task.CompletedTask;
            };

            // Growth and rotation within one poll: the monitor reports only the rotation.
            f.AppendText("old 2\nold 3\n");
            File.Move(f.Path, moved);
            File.WriteAllText(f.Path, "fresh\n");
            await doc.CheckForChangesAsync();
            var rotated = await events.WaitFor(DocumentChangeKind.Rotated);
            await doc.WaitForIndexAsync(Ct);

            Assert.Equal(["old 1", "old 2", "old 3"], atSwitch);
            Assert.Equal(0, generationAtSwitch);
            Assert.Equal(1, doc.Generation);
            Assert.Equal(1, rotated.Generation);
            Assert.Equal("fresh", doc.GetLine(0).Text);
            var kinds = seen.Select(e => e.Kind).Where(k => k is DocumentChangeKind.Appended or DocumentChangeKind.Rotated);
            Assert.Equal([DocumentChangeKind.Appended, DocumentChangeKind.Rotated], kinds);
        }
        finally
        {
            File.Delete(moved);
        }
    }

    [Fact]
    public async Task Rotation_WithFollow_SwitchWaitsForHook_AndSurvivesItsFailure()
    {
        using var f = TempFile.WithText("old\n");
        string moved = f.Path + ".1";
        try
        {
            using var doc = await OpenIndexed(f.Path, Manual);
            doc.Follow = true;
            var events = new EventLog(doc);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            doc.BeforeFollowSwitch = async _ =>
            {
                await release.Task;
                throw new InvalidOperationException("consumer failed");
            };

            File.Move(f.Path, moved);
            File.WriteAllText(f.Path, "fresh\n");
            var check = doc.CheckForChangesAsync();
            await Task.Delay(100, Ct);
            Assert.False(check.IsCompleted);
            Assert.Equal(0, doc.Generation);
            Assert.Equal("old", doc.GetLine(0).Text);

            release.SetResult();
            await check;
            await events.WaitFor(DocumentChangeKind.Rotated);
            await doc.WaitForIndexAsync(Ct);
            Assert.Equal(1, doc.Generation);
            Assert.Equal("fresh", doc.GetLine(0).Text);
        }
        finally
        {
            File.Delete(moved);
        }
    }

    [Fact]
    public async Task Reload_IncrementsGeneration_EventCarriesIt()
    {
        using var f = TempFile.WithText("a\nb\n");
        using var doc = await OpenIndexed(f.Path, Manual);
        var events = new EventLog(doc);
        Assert.Equal(0, doc.Generation);

        f.Truncate(0);
        f.AppendText("x\n");
        await doc.CheckForChangesAsync();
        var reloaded = await events.WaitFor(DocumentChangeKind.Reloaded);
        await doc.WaitForIndexAsync(Ct);

        Assert.Equal(1, reloaded.Generation);
        Assert.Equal(1, doc.Generation);

        f.AppendText("y\n");
        await doc.CheckForChangesAsync();
        var appended = await events.WaitFor(DocumentChangeKind.Appended);
        Assert.Equal(1, appended.Generation);
    }

    [Fact]
    public async Task Rotation_WithoutFollow_StaysOnOldFile()
    {
        using var f = TempFile.WithText("old 1\nold 2\n");
        string moved = f.Path + ".1";
        try
        {
            using var doc = await OpenIndexed(f.Path, Manual);
            var events = new EventLog(doc);

            File.Move(f.Path, moved);
            File.WriteAllText(f.Path, "fresh\n");
            await doc.CheckForChangesAsync();
            await events.WaitFor(DocumentChangeKind.Deleted);

            Assert.True(doc.IsDeleted);
            Assert.Equal(2, doc.LineCount);
            Assert.Equal("old 1", doc.GetLine(0).Text);
            Assert.Equal("old 2", doc.GetLine(1).Text);
        }
        finally
        {
            File.Delete(moved);
        }
    }

    [Fact]
    public async Task Append_DuringIndexing_IndexStaysConsistent()
    {
        const int appended = 10_000;
        var (f, baseLines) = WriteLines(50L * 1024 * 1024);
        using var _ = f;
        using var doc = LogDocument.Open(f.Path, Manual with { ScanBufferSize = 64 * 1024 });

        var writer = Task.Run(() =>
        {
            using var fs = new FileStream(f.Path, FileMode.Append, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            for (int i = 0; i < appended; i++) fs.Write(Encoding.ASCII.GetBytes($"line {i}\n"));
        }, Ct);
        while (!writer.IsCompleted)
        {
            await doc.CheckForChangesAsync();
            await Task.Delay(1, Ct);
        }
        await writer;

        long fileLength = new FileInfo(f.Path).Length;
        for (int i = 0; i < 10 && doc.ByteLength != fileLength; i++)
            await doc.CheckForChangesAsync();
        await doc.WaitForIndexAsync(Ct);

        Assert.Equal(fileLength, doc.ByteLength);
        Assert.True(doc.IsIndexComplete);
        Assert.Equal(CountLf(f.Path), doc.LineCount);
        Assert.Equal(baseLines + appended, doc.LineCount);
        for (int i = 0; i < appended; i++)
            Assert.Equal($"line {i}", doc.GetLine(baseLines + i).Text);
    }

    [Fact]
    public async Task Detached_ExternalExclusiveWriter_ThenReload()
    {
        using var f = TempFile.WithText("old content line\nsecond line\n");
        using var doc = await OpenIndexed(f.Path, Manual with { LockMode = LockMode.Detached });
        var events = new EventLog(doc);

        using (var fs = new FileStream(f.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            fs.SetLength(0);
            fs.Write("new\n"u8);
        }
        await doc.CheckForChangesAsync();
        await events.WaitFor(DocumentChangeKind.Reloaded);
        await doc.WaitForIndexAsync(Ct);

        Assert.Equal(1, doc.LineCount);
        Assert.Equal("new", doc.GetLine(0).Text);
    }

    [Fact]
    public async Task Detached_ExclusiveHolderDuringIndexing_ReadsDoNotThrow_AndIndexCompletesAfterRelease()
    {
        using var f = TempFile.WithText("line0\nline1\nline2\n");
        using var doc = LogDocument.Open(f.Path, Manual with { LockMode = LockMode.Detached }, startIndexing: false);

        using (new FileStream(f.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            doc.StartIndexing();
            await doc.WaitForIndexAsync(Ct); // must not rethrow the sharing violation
            Assert.False(doc.IsIndexComplete);
            doc.ReadLineAt(0);
            Assert.Equal(0, doc.ReadBytes(0, new byte[4]));
            await doc.CheckForChangesAsync(); // still locked: no verdict, no exception
        }

        await doc.CheckForChangesAsync(); // file unchanged: the interrupted scan is re-queued
        await doc.WaitForIndexAsync(Ct);

        Assert.True(doc.IsIndexComplete);
        Assert.Equal(3, doc.LineCount);
        Assert.Equal("line0", doc.GetLine(0).Text); // nothing empty was cached while locked
        Assert.Equal("line1", doc.ReadLineAt(6).Text);
    }

    [Fact]
    public async Task Detached_ExclusiveHolder_GetLineDoesNotThrow()
    {
        using var f = TempFile.WithText("line0\nline1\n");
        using var doc = await OpenIndexed(f.Path, Manual with { LockMode = LockMode.Detached });

        using (new FileStream(f.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            doc.GetLine(1);
            doc.ReadLineAt(0);
        }

        Assert.Equal("line1", doc.GetLine(1).Text);
        Assert.Equal("line0", doc.ReadLineAt(0).Text);
    }

    [Fact]
    public async Task Reload_WhenItFails_IsRetriedAtNextCheck()
    {
        using var f = TempFile.WithText("one\ntwo\nthree\n");
        using var doc = await OpenIndexed(f.Path, Manual);
        var events = new EventLog(doc);
        int faults = 1;
        doc.ReloadFault = () => { if (faults-- > 0) throw new IOException("injected"); };

        f.Truncate(4);
        await doc.CheckForChangesAsync(); // monitor accepts the change, the reload fails
        Assert.Equal(3, doc.LineCount);

        await doc.CheckForChangesAsync(); // file unchanged since: the reload is retried
        var e = await events.WaitFor(DocumentChangeKind.Reloaded);
        await doc.WaitForIndexAsync(Ct);

        Assert.Equal(4, e.NewLength);
        Assert.Equal(1, doc.LineCount);
        Assert.Equal("one", doc.GetLine(0).Text);
        Assert.True(doc.IsIndexComplete);
    }

    [Fact]
    public async Task Reloads_WhileReading_NeverBreakReaders()
    {
        var (f, _) = WriteLines(4L * 1024 * 1024);
        using var _f = f;
        byte[] tail = File.ReadAllBytes(f.Path)[(int)(new FileInfo(f.Path).Length / 2)..];
        using var doc = await OpenIndexed(f.Path, Manual with { ScanBufferSize = 64 * 1024 });

        using var stop = new CancellationTokenSource();
        // Every reader must read at least once; on a machine with few cores some may start late.
        using var started = new CountdownEvent(4);
        var readers = Enumerable.Range(0, 4).Select(seed => Task.Factory.StartNew(() =>
        {
            var rng = new Random(seed);
            long reads = 0;
            while (!stop.IsCancellationRequested)
            {
                long offset = rng.NextInt64(0, 4L * 1024 * 1024);
                doc.LineAtOffset(offset);
                doc.FindNextLineStart(offset);
                doc.ReadLineAt(offset, 256);
                long count = doc.LineCount;
                if (count > 0)
                {
                    try { doc.GetLine(rng.NextInt64(count), 256); }
                    catch (ArgumentOutOfRangeException) { } // count from a superseded index
                }
                if (reads++ == 0) started.Signal();
            }
            return reads;
        }, TaskCreationOptions.LongRunning)).ToArray();
        Assert.True(started.Wait(TimeSpan.FromSeconds(30), Ct), "readers did not start");

        long half = new FileInfo(f.Path).Length / 2;
        for (int i = 0; i < 20; i++)
        {
            f.Truncate(half);
            await doc.CheckForChangesAsync();
            f.AppendBytes(tail);
            await doc.CheckForChangesAsync();
        }
        await doc.WaitForIndexAsync(Ct);
        stop.Cancel();
        long[] reads = await Task.WhenAll(readers);

        Assert.All(reads, r => Assert.True(r > 0));
        Assert.True(doc.IsIndexComplete);
        Assert.Equal(CountLf(f.Path), doc.LineCount);
    }

    [Fact]
    public async Task Detached_Deleted_KeepsCachedLinesReadable()
    {
        using var f = TempFile.WithText("one\ntwo\n");
        using var doc = await OpenIndexed(f.Path, Manual with { LockMode = LockMode.Detached });
        Assert.Equal("one", doc.GetLine(0).Text); // caches the block
        Assert.Equal("two", doc.GetLine(1).Text);

        File.Delete(f.Path);
        await doc.CheckForChangesAsync();

        Assert.True(doc.IsDeleted);
        Assert.Equal(8, doc.ByteLength);
        Assert.Equal("one", doc.GetLine(0).Text);
        Assert.Equal("two", doc.GetLine(1).Text);
        var buf = new byte[8];
        Assert.Equal(8, doc.ReadBytes(0, buf));
    }

    [Fact]
    public async Task ChangeLockMode_OnDeletedDocument_IsRefusedAndKeepsHandle()
    {
        using var f = TempFile.WithText("one\ntwo\n");
        using var doc = await OpenIndexed(f.Path, Manual);

        File.Delete(f.Path);
        await doc.CheckForChangesAsync();
        Assert.True(doc.IsDeleted);

        Assert.Throws<InvalidOperationException>(() => doc.ChangeLockMode(LockMode.Detached));
        Assert.Equal(LockMode.None, doc.LockMode);
        Assert.Equal("one", doc.GetLine(0).Text); // never cached: read through the kept handle
        Assert.Equal("two", doc.GetLine(1).Text);
    }

    [Fact]
    public async Task ChangeLockMode_AfterUnfollowedRotation_IsRefusedAndStaysOnOldFile()
    {
        using var f = TempFile.WithText("old 1\nold 2\n");
        string moved = f.Path + ".1";
        try
        {
            using var doc = await OpenIndexed(f.Path, Manual);
            File.Move(f.Path, moved);
            File.WriteAllText(f.Path, "fresh\n");
            await doc.CheckForChangesAsync();
            Assert.True(doc.IsDeleted);

            Assert.Throws<InvalidOperationException>(() => doc.ChangeLockMode(LockMode.Detached));
            Assert.Equal(LockMode.None, doc.LockMode);

            await doc.CheckForChangesAsync();
            await doc.WaitForIndexAsync(Ct);
            Assert.True(doc.IsDeleted);
            Assert.Equal(2, doc.LineCount);
            Assert.Equal("old 2", doc.GetLine(1).Text);
        }
        finally
        {
            File.Delete(moved);
        }
    }

    [Fact]
    public async Task ChangeLockMode_WaitsForRunningCheck()
    {
        using var f = TempFile.WithText("a\n");
        using var doc = await OpenIndexed(f.Path, Manual);

        await doc.CheckGate.WaitAsync(Ct); // a check is running
        Task change;
        try
        {
            change = Task.Run(() => doc.ChangeLockMode(LockMode.Detached), Ct);
            await Task.Delay(100, Ct);
            Assert.False(change.IsCompleted);
        }
        finally
        {
            doc.CheckGate.Release();
        }
        await change.WaitAsync(EventTimeout, Ct);
        Assert.Equal(LockMode.Detached, doc.LockMode);
    }

    [Fact]
    public async Task ChangeLockMode_DuringIndexing_IndexCompletesWithCorrectContent()
    {
        var (f, lines) = WriteLines(20L * 1024 * 1024);
        using var _ = f;
        using var doc = LogDocument.Open(f.Path, Manual with { ScanBufferSize = 64 * 1024 });

        doc.ChangeLockMode(LockMode.Detached);
        doc.ChangeLockMode(LockMode.None);
        doc.ChangeLockMode(LockMode.Detached);
        doc.ChangeLockMode(LockMode.None);
        await doc.WaitForIndexAsync(Ct);

        Assert.True(doc.IsIndexComplete);
        Assert.Equal(LockMode.None, doc.LockMode);
        Assert.Equal(lines, doc.LineCount);
        Assert.Equal(CountLf(f.Path), doc.LineCount);
        string expected = "2026-12-09 12:00:00.000 INFO  [worker-7] Processed request id=123456 in 42 ms";
        Assert.Equal(expected, doc.GetLine(0).Text);
        Assert.Equal(expected, doc.GetLine(lines / 2).Text);
        Assert.Equal(expected, doc.GetLine(lines - 1).Text);
    }

    [Fact]
    public async Task WatcherHints_WhileCheckRuns_AreCoalescedToOneCheck()
    {
        using var f = TempFile.WithText("a\n");
        using var doc = await OpenIndexed(f.Path, Manual);

        await doc.CheckGate.WaitAsync(Ct); // a long-running check holds the gate
        Task first;
        try
        {
            for (int i = 0; i < 100; i++)
            {
                doc.Hint();
                await Task.Yield();
            }
            first = doc.LastHintTask;
            await Task.Delay(50, Ct); // let hinted tasks reach the gate
            for (int i = 0; i < 100; i++) doc.Hint();
        }
        finally
        {
            doc.CheckGate.Release();
        }
        await first.WaitAsync(EventTimeout, Ct);
        await doc.LastHintTask.WaitAsync(EventTimeout, Ct);
        Assert.Equal(1, doc.HintedChecks);

        // Once that check ran, a new hint starts a new one.
        doc.Hint();
        await doc.LastHintTask.WaitAsync(EventTimeout, Ct);
        Assert.Equal(2, doc.HintedChecks);
    }

    [Fact]
    public async Task BackgroundMonitor_DetectsAppend()
    {
        using var f = TempFile.WithText("a\nb\n");
        using var doc = await OpenIndexed(f.Path,
            new LogDocumentOptions { MonitorChanges = true, PollInterval = TimeSpan.FromMilliseconds(50) });
        var events = new EventLog(doc);

        f.AppendText("c\n");
        var e = await events.WaitFor(DocumentChangeKind.Appended, TimeSpan.FromSeconds(2));

        Assert.Equal(6, e.NewLength);
    }

    /// <summary>Writes about <paramref name="size"/> bytes of LF-terminated lines; returns the line count.</summary>
    private static (TempFile File, long Lines) WriteLines(long size)
    {
        var line = "2026-12-09 12:00:00.000 INFO  [worker-7] Processed request id=123456 in 42 ms\n"u8;
        var chunk = new byte[1 << 20];
        int n = 0, perChunk = 0;
        while (n + line.Length <= chunk.Length) { line.CopyTo(chunk.AsSpan(n)); n += line.Length; perChunk++; }
        var f = TempFile.WithBytes([]);
        long lines = 0;
        using var fs = new FileStream(f.Path, FileMode.Append, FileAccess.Write);
        for (long written = 0; written < size; written += n)
        {
            fs.Write(chunk, 0, n);
            lines += perChunk;
        }
        return (f, lines);
    }

    private static long CountLf(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var buf = new byte[1 << 20];
        long count = 0;
        int n;
        while ((n = fs.Read(buf, 0, buf.Length)) > 0) count += buf.AsSpan(0, n).Count((byte)'\n');
        return count;
    }
}
