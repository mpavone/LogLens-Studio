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
}
