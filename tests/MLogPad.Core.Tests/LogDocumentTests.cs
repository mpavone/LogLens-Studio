using System.Diagnostics;
using System.Text;
using MLogPad.Core.Documents;
using MLogPad.Core.Tests.TestSupport;
using MLogPad.Core.Text;

namespace MLogPad.Core.Tests;

public class LogDocumentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<LogDocument> OpenIndexed(string path, LogDocumentOptions? options = null)
    {
        var doc = LogDocument.Open(path, options);
        await doc.WaitForIndexAsync(Ct);
        return doc;
    }

    [Fact]
    public async Task GetLine_ReturnsTextWithoutTerminators()
    {
        using var f = TempFile.WithText("one\r\ntwo\nthree");
        using var doc = await OpenIndexed(f.Path);

        Assert.True(doc.IsIndexComplete);
        Assert.Equal(3, doc.LineCount);
        Assert.Equal("one", doc.GetLine(0).Text);
        Assert.Equal("two", doc.GetLine(1).Text);
        Assert.Equal("three", doc.GetLine(2).Text);
        Assert.Equal(5, doc.GetLine(0).NextLineStart);
        Assert.Equal(3, doc.GetLine(0).ContentEndOffset);
        Assert.Equal(0, doc.GetLine(0).Line);
        Assert.False(doc.GetLine(0).IsTruncated);
        Assert.Equal(14, doc.GetLine(2).NextLineStart);
        Assert.Equal(LineEnding.Lf, doc.DominantLineEnding);
        Assert.Equal(14, doc.ByteLength);
    }

    [Fact]
    public async Task Utf16File_DecodesLines()
    {
        using var f = TempFile.WithText("α\nβ", new UnicodeEncoding(false, true));
        using var doc = await OpenIndexed(f.Path);

        Assert.Equal(TextEncodingKind.Utf16LE, doc.Encoding.Kind);
        Assert.Equal(2, doc.LineCount);
        Assert.Equal("α", doc.GetLine(0).Text);
        Assert.Equal("β", doc.GetLine(1).Text);
        Assert.Equal(2, doc.GetLine(0).StartOffset);
    }

    [Fact]
    public async Task LongLine_IsTruncatedOnCodePoint()
    {
        using var f = TempFile.WithText(new string('é', 70_000));
        using var doc = await OpenIndexed(f.Path);

        var line = doc.GetLine(0);
        Assert.Equal(32768, line.Text.Length);
        Assert.True(line.IsTruncated);
        Assert.Equal(140_000, line.ContentEndOffset);
        Assert.Equal(140_000, line.NextLineStart);

        var odd = doc.GetLine(0, 65537); // cut in the middle of an "é"
        Assert.Equal(32768, odd.Text.Length);
        Assert.DoesNotContain('�', odd.Text);

        var full = doc.GetLine(0, int.MaxValue);
        Assert.Equal(70_000, full.Text.Length);
        Assert.False(full.IsTruncated);
    }

    [Fact]
    public async Task LineExactlyMaxBytes_IsNotTruncated()
    {
        using var f = TempFile.WithText("abcd\r\nx");
        using var doc = await OpenIndexed(f.Path);

        var line = doc.GetLine(0, 4);
        Assert.Equal("abcd", line.Text);
        Assert.False(line.IsTruncated);

        var cut = doc.GetLine(0, 3);
        Assert.Equal("abc", cut.Text);
        Assert.True(cut.IsTruncated);
        Assert.Equal(4, cut.ContentEndOffset);
        Assert.Equal(6, cut.NextLineStart);
    }

    [Fact]
    public async Task LineLongerThanBlock_ReadsCorrectly()
    {
        using var f = TempFile.WithText(new string('x', 10000) + "\nend");
        using var doc = await OpenIndexed(f.Path, new LogDocumentOptions { BlockSize = 4096 });

        Assert.Equal(new string('x', 10000), doc.GetLine(0).Text);
        Assert.Equal("end", doc.GetLine(1).Text);
    }

    [Fact]
    public void ReadLineAt_WorksBeforeIndexing()
    {
        using var f = TempFile.WithText("ab\ncd");
        using var doc = LogDocument.Open(f.Path);

        Assert.Equal(3, doc.FindNextLineStart(1));
        Assert.Equal(3, doc.FindNextLineStart(3));
        Assert.Equal(0, doc.FindNextLineStart(0));
        Assert.Equal(5, doc.FindNextLineStart(4));
        var line = doc.ReadLineAt(3);
        Assert.Equal("cd", line.Text);
        Assert.Equal(3, line.StartOffset);
        Assert.Equal(5, line.NextLineStart);
        Assert.True(line.Line is -1 or 1);
    }

    [Fact]
    public async Task FindNextLineStart_UsesIndexAndHandlesTrailingLf()
    {
        using var f = TempFile.WithText("ab\ncd\n");
        using var doc = await OpenIndexed(f.Path);

        Assert.Equal(3, doc.FindNextLineStart(1));
        Assert.Equal(3, doc.FindNextLineStart(3));
        Assert.Equal(6, doc.FindNextLineStart(4)); // trailing LF starts no line
        Assert.Equal(6, doc.FindNextLineStart(100));
    }

    [Fact]
    public async Task LineAtOffset()
    {
        using var f = TempFile.WithText("ab\ncd");
        using var doc = await OpenIndexed(f.Path);

        Assert.Equal(0, doc.LineAtOffset(0));
        Assert.Equal(0, doc.LineAtOffset(2));
        Assert.Equal(1, doc.LineAtOffset(4));
        Assert.Equal(-1, doc.LineAtOffset(doc.ByteLength + 10));
        Assert.Equal(1, doc.ReadLineAt(3).Line);
    }

    [Fact]
    public void FirstLine_AvailableQuickly()
    {
        using var f = WriteLargeFile(200L * 1024 * 1024);
        WarmUp(f.Path);
        using (var warm = LogDocument.Open(f.Path)) warm.ReadLineAt(0);

        var sw = Stopwatch.StartNew();
        using var doc = LogDocument.Open(f.Path);
        var line = doc.ReadLineAt(0);
        sw.Stop();

        Assert.StartsWith("2026-12-09 12:00:00.000 INFO", line.Text);
        Assert.True(sw.ElapsedMilliseconds < 200, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task GetLine_AfterTruncation_DoesNotThrow()
    {
        using var f = TempFile.WithText("aaaa\nbbbb\ncccc");
        using var doc = await OpenIndexed(f.Path);

        f.Truncate(6);
        var line = doc.GetLine(2);
        Assert.Equal(10, line.StartOffset);
        Assert.NotNull(line.Text);
    }

    [Fact]
    public async Task EncodingOverride_IsUsed()
    {
        using var f = TempFile.WithBytes([0x68, 0xE9]);
        using var doc = await OpenIndexed(f.Path, new LogDocumentOptions { EncodingOverride = Encoding.Latin1 });

        Assert.Equal("hé", doc.GetLine(0).Text);
    }

    [Fact]
    public async Task ShortLatin1File_IsDetectedAsSingleByte()
    {
        using var f = TempFile.WithBytes([0x63, 0x61, 0x66, 0xE9]);
        using var doc = await OpenIndexed(f.Path);

        Assert.Equal(TextEncodingKind.SingleByte, doc.Encoding.Kind);
        Assert.Equal("café", doc.GetLine(0).Text);
    }

    [Fact]
    public async Task Indexing_RaisesIndexCompleted()
    {
        using var f = WriteLargeFile(4L * 1024 * 1024);
        var kinds = new List<DocumentChangeKind>();
        var completed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var doc = LogDocument.Open(f.Path, null, startIndexing: false);
        doc.Changed += (_, e) =>
        {
            lock (kinds) kinds.Add(e.Kind);
            if (e.Kind == DocumentChangeKind.IndexCompleted) completed.TrySetResult(e.NewLength);
        };
        doc.StartIndexing();
        await doc.WaitForIndexAsync(Ct);
        long completedLength = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.True(doc.IsIndexComplete);
        lock (kinds) Assert.Equal(DocumentChangeKind.IndexCompleted, kinds[^1]);
        Assert.Equal(doc.ByteLength, completedLength);
        Assert.Equal(doc.FindNextLineStart(doc.ByteLength - 1), doc.ByteLength);
        Assert.Equal(doc.ByteLength / 78, doc.LineCount);
    }

    [Fact]
    public async Task Indexing_ReportsScannedBytes_Monotonically()
    {
        using var f = WriteLargeFile(4L * 1024 * 1024);
        var progress = new List<DocumentChangedEventArgs>();
        using var doc = LogDocument.Open(f.Path,
            new LogDocumentOptions { MonitorChanges = false, ScanBufferSize = 64 * 1024 }, startIndexing: false);
        doc.ProgressInterval = TimeSpan.Zero; // report after every buffer
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        doc.Changed += (_, e) =>
        {
            if (e.Kind == DocumentChangeKind.IndexProgress) lock (progress) progress.Add(e);
            if (e.Kind == DocumentChangeKind.IndexCompleted) completed.TrySetResult();
        };
        Assert.Equal(0, doc.IndexedBytes);

        doc.StartIndexing();
        await doc.WaitForIndexAsync(Ct);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.Equal(doc.ByteLength, doc.IndexedBytes);
        lock (progress)
        {
            Assert.True(progress.Count > 1);
            for (int i = 1; i < progress.Count; i++)
                Assert.True(progress[i].NewLength > progress[i - 1].NewLength);
            Assert.All(progress, e => Assert.Equal(doc.ByteLength, e.OldLength));
            Assert.Equal(doc.ByteLength, progress[^1].NewLength);
        }
    }

    [Fact]
    public async Task ThrowingHandler_DoesNotStopIndexingOrOtherHandlers()
    {
        using var f = WriteLargeFile(4L * 1024 * 1024);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var doc = LogDocument.Open(f.Path, null, startIndexing: false);
        doc.Changed += (_, _) => throw new InvalidOperationException("handler failure");
        doc.Changed += (_, e) => { if (e.Kind == DocumentChangeKind.IndexCompleted) completed.TrySetResult(); };
        doc.StartIndexing();

        await doc.WaitForIndexAsync(Ct);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(doc.IsIndexComplete);
    }

    [Fact]
    public async Task Dispose_FromChangedHandler_ReturnsPromptly()
    {
        using var f = TempFile.WithText("a\nb\n");
        var disposed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var doc = LogDocument.Open(f.Path, null, startIndexing: false);
        doc.Changed += (_, e) =>
        {
            if (e.Kind != DocumentChangeKind.IndexCompleted) return;
            var sw = Stopwatch.StartNew();
            doc.Dispose();
            disposed.TrySetResult(sw.ElapsedMilliseconds);
        };
        doc.StartIndexing();

        long elapsed = await disposed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.True(elapsed < 1000, $"Dispose took {elapsed} ms");
    }

    [Fact]
    public void LongUnterminatedLine_BeforeIndexing_IsBoundedAndEndUnknown()
    {
        using var f = TempFile.WithBytes(Enumerable.Repeat((byte)'x', 20 * 1024 * 1024).ToArray());
        using var doc = LogDocument.Open(f.Path, null, startIndexing: false);

        var sw = Stopwatch.StartNew();
        var line = doc.ReadLineAt(0);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 200, $"took {sw.ElapsedMilliseconds} ms");
        Assert.Equal(LineText.DefaultMaxBytes, line.Text.Length);
        Assert.True(line.IsTruncated);
        Assert.Equal(-1, line.NextLineStart);
        Assert.Equal(-1, line.ContentEndOffset);
        Assert.Equal(-1, doc.FindNextLineStart(1));
    }

    [Fact]
    public void UnterminatedLine_EndingWithinSearchBound_HasKnownEnd()
    {
        using var f = TempFile.WithBytes(Enumerable.Repeat((byte)'x', 3 * 1024 * 1024).ToArray());
        using var doc = LogDocument.Open(f.Path, null, startIndexing: false);

        var line = doc.ReadLineAt(0);
        Assert.True(line.IsTruncated);
        Assert.Equal(3 * 1024 * 1024, line.NextLineStart);
        Assert.Equal(3 * 1024 * 1024, line.ContentEndOffset);
        Assert.Equal(3 * 1024 * 1024, doc.FindNextLineStart(1));
    }

    [Fact]
    public async Task LongUnterminatedLine_AfterIndexing_HasKnownEnd()
    {
        using var f = TempFile.WithBytes(Enumerable.Repeat((byte)'x', 20 * 1024 * 1024).ToArray());
        using var doc = await OpenIndexed(f.Path);

        var line = doc.GetLine(0);
        Assert.True(line.IsTruncated);
        Assert.Equal(doc.ByteLength, line.NextLineStart);
        Assert.Equal(doc.ByteLength, line.ContentEndOffset);
    }

    [Fact]
    public void ReadBytes_ReadsThroughCache()
    {
        using var f = TempFile.WithText("0123456789");
        using var doc = LogDocument.Open(f.Path);
        var buf = new byte[4];
        Assert.Equal(4, doc.ReadBytes(3, buf));
        Assert.Equal("3456", Encoding.ASCII.GetString(buf));
    }

    [Fact]
    public void Dispose_WhileIndexing_StopsQuickly()
    {
        using var f = WriteLargeFile(64L * 1024 * 1024);
        var doc = LogDocument.Open(f.Path, new LogDocumentOptions { ScanBufferSize = 64 * 1024 });
        var sw = Stopwatch.StartNew();
        doc.Dispose();
        Assert.True(sw.ElapsedMilliseconds < 2000, $"took {sw.ElapsedMilliseconds} ms");
    }

    private static TempFile WriteLargeFile(long size)
    {
        var line = "2026-12-09 12:00:00.000 INFO  [worker-7] Processed request id=123456 in 42 ms\n"u8;
        var chunk = new byte[1 << 20];
        int n = 0;
        while (n + line.Length <= chunk.Length) { line.CopyTo(chunk.AsSpan(n)); n += line.Length; }
        var f = TempFile.WithBytes([]);
        using var fs = new FileStream(f.Path, FileMode.Append, FileAccess.Write);
        for (long written = 0; written < size; written += n) fs.Write(chunk, 0, n);
        return f;
    }

    private static void WarmUp(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var buf = new byte[1 << 20];
        while (fs.Read(buf, 0, buf.Length) > 0) { }
    }

    [Fact]
    public void Open_Detached_FileHeldExclusively_ThrowsFileLockException()
    {
        // Linux/macOS: .NET's FileShare.None takes an flock that the Detached read's shared flock
        // conflicts with; Windows: a sharing violation. Either way the open cannot read the sample.
        using var f = TempFile.WithText("abc\n");
        using var holder = new FileStream(f.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var ex = Assert.Throws<MLogPad.Core.IO.FileLockException>(() =>
            LogDocument.Open(f.Path, new LogDocumentOptions { LockMode = MLogPad.Core.IO.LockMode.Detached }));
        Assert.Equal(MLogPad.Core.IO.LockMode.Detached, ex.RequestedMode);
    }
}
