using System.Text;
using LogLens.Core.Formatting;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Formatting;

public class FormattedCopyWriterTests
{
    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    [Fact]
    public void WriteLine_WritesUtf8Lf_AndDepthBytes()
    {
        using var dir = new TempFolder();
        string path = Path.Combine(dir.Path, "c.txt");
        using (var w = new FormattedCopyWriter(path, trackRecords: false))
        {
            w.WriteLine(B("a"), 0, 0);
            w.WriteLine(B("  b"), 1, 2);
            w.WriteLine(B("c"), 0, 4);
            w.Complete();
            Assert.Equal(3, w.LinesWritten);
        }
        Assert.Equal("a\n  b\nc\n", File.ReadAllText(path));
        Assert.Equal(new byte[] { 0, 1, 0 }, File.ReadAllBytes(path + ".depth"));
    }

    [Fact]
    public void Flush_ByTime()
    {
        using var dir = new TempFolder();
        string path = Path.Combine(dir.Path, "c.txt");
        using var w = new FormattedCopyWriter(path, trackRecords: false);
        w.WriteLine(B("x"), 0, 0);
        var deadline = DateTime.UtcNow.AddSeconds(1);
        while (new FileInfo(path).Length == 0 && DateTime.UtcNow < deadline) Thread.Sleep(10);
        Assert.Equal(2, new FileInfo(path).Length);
    }

    [Fact]
    public void WriteError_ExactText()
    {
        using var dir = new TempFolder();
        string path = Path.Combine(dir.Path, "c.txt");
        using (var w = new FormattedCopyWriter(path, trackRecords: false))
        {
            w.WriteError(new FormatError(0, 5321004, "unexpected '}'"), "JSON");
            w.Complete();
            Assert.Single(w.Errors);
        }
        Assert.Equal("⚠ JSON error at line 1, byte 5,321,004: unexpected '}'\n", File.ReadAllText(path));
        Assert.Equal(new byte[] { 0 }, File.ReadAllBytes(path + ".depth"));
    }

    [Fact]
    public void ManyErrors_CountExact_ListCapped()
    {
        using var dir = new TempFolder();
        using var w = new FormattedCopyWriter(Path.Combine(dir.Path, "c.txt"), trackRecords: false);
        const int errors = FormattedCopyWriter.KeptErrors * 5 + 7;
        for (int i = 0; i < errors; i++) w.WriteError(new FormatError(i, i * 10L, "bad"), "JSON");
        w.Complete();

        Assert.Equal(errors, w.ErrorCount);
        Assert.Equal(errors, w.LinesWritten);   // every error is still a line of the copy
        Assert.Equal(FormattedCopyWriter.KeptErrors, w.Errors.Count);
        Assert.Equal(new FormatError(0, 0, "bad"), w.Errors[0]);
        Assert.Equal(new FormatError(999, 9990, "bad"), w.Errors[^1]);
    }

    [Fact]
    public void CopyRaw_SplitsLines()
    {
        using var dir = new TempFolder();
        string path = Path.Combine(dir.Path, "c.txt");
        using (var w = new FormattedCopyWriter(path, trackRecords: false))
        {
            w.CopyRaw(B("x\ny"), 0);
            w.Complete();
            Assert.Equal(2, w.LinesWritten);
        }
        Assert.Equal("x\ny\n", File.ReadAllText(path));
    }

    [Fact]
    public void Records_TrackFirstLines_WhenEnabled()
    {
        using var dir = new TempFolder();
        using var w = new FormattedCopyWriter(Path.Combine(dir.Path, "c.txt"), trackRecords: true);
        w.BeginRecord(0); w.WriteLine(B("{"), 0, 0); w.WriteLine(B("}"), 0, 1);
        w.BeginRecord(1); w.WriteLine(B("{}"), 0, 2);
        Assert.Equal(2, w.Records!.Count);
        Assert.Equal((0L, 2L), w.Records.RangeOf(0));
        Assert.Equal((2L, 1L), w.Records.RangeOf(1));
    }

    [Fact]
    public void CopyRaw_MapsCheckpointOffsets()
    {
        using var dir = new TempFolder();
        using var w = new FormattedCopyWriter(Path.Combine(dir.Path, "c.txt"), trackRecords: false);
        var raw = new StringBuilder();
        long expected = 5000;
        for (int i = 0; i < 1100; i++)
        {
            if (i == 1024) expected = 5000 + raw.Length;
            raw.Append("line").Append(i).Append('\n');
        }
        w.CopyRaw(B(raw.ToString()), 5000);
        Assert.Equal(1100, w.LinesWritten);
        Assert.Equal(expected, w.Positions.SourceOffsetOf(1024));
    }

    [Fact]
    public void CopyRaw_StripsCarriageReturnBeforeLf()
    {
        using var dir = new TempFolder();
        string path = Path.Combine(dir.Path, "c.txt");
        using (var w = new FormattedCopyWriter(path, trackRecords: false))
        {
            w.CopyRaw(B("x\r\ny\r\n\r\nz"), 0);
            w.Complete();
            Assert.Equal(4, w.LinesWritten);
        }
        Assert.Equal("x\ny\n\nz\n", File.ReadAllText(path));
    }

    [Fact]
    public void LineParts_FormOneLine_WithDepthAndCheckpoint()
    {
        using var dir = new TempFolder();
        string path = Path.Combine(dir.Path, "c.txt");
        using (var w = new FormattedCopyWriter(path, trackRecords: false))
        {
            w.WriteLinePart(B("  \"s\": \"ab"));
            w.WriteLinePart(B("cd\""));
            w.EndLine(1, 42);
            w.WriteLine(B("}"), 0, 50);
            w.Complete();
            Assert.Equal(2, w.LinesWritten);
            Assert.Equal(42, w.Positions.SourceOffsetOf(0));
        }
        Assert.Equal("  \"s\": \"abcd\"\n}\n", File.ReadAllText(path));
        Assert.Equal(new byte[] { 1, 0 }, File.ReadAllBytes(path + ".depth"));
    }

    [Fact]
    public void LineParts_LargerThanFlushSize_AreWrittenOut_BeforeTheLineEnds()
    {
        using var dir = new TempFolder();
        string path = Path.Combine(dir.Path, "c.txt");
        using var w = new FormattedCopyWriter(path, trackRecords: false);
        var part = new byte[100_000];
        Array.Fill(part, (byte)'x');
        w.WriteLinePart(part);
        Assert.True(new FileInfo(path).Length >= part.Length);   // flushed without waiting for EndLine
        Assert.Equal(0, w.LinesWritten);
        w.EndLine(0, 0);
        w.Complete();
        Assert.Equal(1, w.LinesWritten);
        Assert.Equal(part.Length + 1, new FileInfo(path).Length);
    }

    [Fact]
    public void EndLine_WithoutParts_WritesAnEmptyLine()
    {
        using var dir = new TempFolder();
        string path = Path.Combine(dir.Path, "c.txt");
        using (var w = new FormattedCopyWriter(path, trackRecords: false))
        {
            w.EndLine(2, 0);
            w.Complete();
        }
        Assert.Equal("\n", File.ReadAllText(path));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(path + ".depth"));
    }

    private sealed class FailingStream : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("disk full");
        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("disk full");
    }

    [Fact]
    public void TimerFlushFailure_IsLatched_AndRethrownToTheFormatterThread()
    {
        var w = new FormattedCopyWriter(() => new FailingStream(), () => new MemoryStream(), () => new MemoryStream(), trackRecords: false);
        try
        {
            w.WriteLine(B("x"), 0, 0);
            Thread.Sleep(300);   // the timer flushes (and fails) without crashing the process
            var ex = Assert.Throws<IOException>(() => w.WriteLine(B("y"), 0, 1));
            Assert.Equal("disk full", ex.Message);
            Assert.Throws<IOException>(() => w.Complete());
        }
        finally { w.Dispose(); }   // must not throw
    }

    [Fact]
    public void Dispose_DoesNotThrow_AfterFailureOnCompletePath()
    {
        var w = new FormattedCopyWriter(() => new FailingStream(), () => new MemoryStream(), () => new MemoryStream(), trackRecords: false);
        w.WriteLine(B("x"), 0, 0);
        Assert.Throws<IOException>(() => w.Complete());
        w.Dispose();
    }

    [Fact]
    public void OffsetsFile_OneToTwoBytesPerLine_ForSmallDeltas()
    {
        using var dir = new TempFolder();
        string path = Path.Combine(dir.Path, "c.txt");
        using (var w = new FormattedCopyWriter(path, trackRecords: false))
        {
            for (int i = 0; i < 1000; i++) w.WriteLine(B("x"), 0, i * 37L);
            w.Complete();
        }
        long size = new FileInfo(path + ".offsets").Length;
        Assert.InRange(size, 1000, 2000);
    }

    [Fact]
    public void OffsetsFailure_IsLatchedToo()
    {
        var w = new FormattedCopyWriter(() => new MemoryStream(), () => new MemoryStream(), () => new FailingStream(), trackRecords: false);
        try
        {
            w.WriteLine(B("x"), 0, 0);
            Assert.Throws<IOException>(() => w.Complete());
            Assert.Throws<IOException>(() => w.WriteLine(B("y"), 0, 1));
        }
        finally { w.Dispose(); }
    }
}
