using System.Text;
using LogLens.Core.Documents;
using LogLens.Core.Formatting;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Formatting;

public class PositionMapTests
{
    [Fact]
    public void PositionMap_NearestCheckpoint()
    {
        var map = new PositionMap();
        for (long line = 0; line <= 5000; line++) map.Observe(line, line * 10);
        Assert.Equal(2048L * 10, map.SourceOffsetOf(3000));
        Assert.Equal(2048, map.FormattedLineOf(25_000));
    }

    private static long OffsetOf(long line) => line * 37 + line % 3;

    private static FormattedCopyWriter Fill(string copy, int lines, Func<long, long>? offsetOf = null)
    {
        offsetOf ??= OffsetOf;
        var w = new FormattedCopyWriter(copy, trackRecords: false);
        for (long i = 0; i < lines; i++) w.WriteLine("x"u8, 0, offsetOf(i));
        w.Complete();
        return w;
    }

    [Fact]
    public void Offsets_RoundTrip_Exact()
    {
        using var dir = new TempFolder();
        using var w = Fill(Path.Combine(dir.Path, "c.txt"), 5000);
        foreach (long n in new long[] { 0, 1, 1023, 1024, 1025, 4999 })
            Assert.Equal(OffsetOf(n), w.Positions.ExactSourceOffsetOf(n));
        Assert.Equal(3000, w.Positions.ExactFormattedLineOf(OffsetOf(3000)));
        Assert.Equal(3000, w.Positions.ExactFormattedLineOf(OffsetOf(3000) + 1));
        Assert.Equal(4999, w.Positions.ExactFormattedLineOf(long.MaxValue));
        Assert.Equal(0, w.Positions.ExactFormattedLineOf(-5));
    }

    [Fact]
    public void Offsets_NegativeDelta_Zigzag()
    {
        using var dir = new TempFolder();
        using var w = Fill(Path.Combine(dir.Path, "c.txt"), 20, i => i == 7 ? 5 : i * 100);
        Assert.Equal(5, w.Positions.ExactSourceOffsetOf(7));
        Assert.Equal(800, w.Positions.ExactSourceOffsetOf(8));
        Assert.Equal(19, w.Positions.ExactFormattedLineOf(1900));
        Assert.Equal(7, w.Positions.ExactFormattedLineOf(50));   // last line at or below, within the block
    }

    [Fact]
    public void Offsets_UnflushedLines_FallBackToCheckpoint()
    {
        var map = new PositionMap("/nonexistent/none.offsets");
        for (long line = 0; line <= 2048; line++) map.Observe(line, line * 10, line * 2);
        Assert.Equal(1024 * 10, map.ExactSourceOffsetOf(1500));
        Assert.Equal(1024, map.ExactFormattedLineOf(15_000));
    }

    [Fact]
    public void Offsets_FileDeleted_FallsBack()
    {
        using var dir = new TempFolder();
        string copy = Path.Combine(dir.Path, "c.txt");
        using var w = Fill(copy, 3000);
        File.Delete(copy + ".offsets");
        Assert.Equal(OffsetOf(1024), w.Positions.ExactSourceOffsetOf(2000));
        Assert.Equal(1024, w.Positions.ExactFormattedLineOf(OffsetOf(2000)));
    }

    [Fact]
    public void OffsetsFile_StaysSmall_ForBigJson()
    {
        using var dir = new TempFolder();
        string copy = Path.Combine(dir.Path, "c.txt");
        using (var w = new FormattedCopyWriter(copy, trackRecords: false))
        {
            long offset = 0;
            for (int i = 0; i < 1_000_000; i++)
            {
                w.WriteLine("    \"key\": \"some value of the member\","u8, 2, offset);
                offset += 40;
            }
            w.Complete();
        }
        Assert.True(new FileInfo(copy + ".offsets").Length * 10 <= new FileInfo(copy).Length);
    }
    [Fact]
    public void SharedOffsets_MapToTheFirstLineOfTheTie()
    {
        // Transcoded sources give every line of a window the window's start: groups of lines share one offset, and a
        // group may span checkpoints (lines 0..2999 at 2, 3000..5999 at 1000, 6000..9000 at 2000).
        using var dir = new TempFolder();
        using var w = Fill(Path.Combine(dir.Path, "c.txt"), 9001, i => i < 3000 ? 2 : i < 6000 ? 1000 : 2000);
        Assert.Equal(0, w.Positions.ExactFormattedLineOf(2));
        Assert.Equal(0, w.Positions.ExactFormattedLineOf(999));
        Assert.Equal(3000, w.Positions.ExactFormattedLineOf(1000));
        Assert.Equal(3000, w.Positions.ExactFormattedLineOf(1500));
        Assert.Equal(6000, w.Positions.ExactFormattedLineOf(long.MaxValue));
        Assert.Equal(0, w.Positions.FormattedLineOf(999));
        Assert.Equal(3072, w.Positions.FormattedLineOf(1500));   // the first checkpoint at 1000
    }

    [Fact]
    public void SharedOffsets_TieStartsAtACheckpoint()
    {
        using var dir = new TempFolder();
        using var w = Fill(Path.Combine(dir.Path, "c.txt"), 4000, i => i < 2048 ? i : 5000);
        Assert.Equal(2048, w.Positions.ExactFormattedLineOf(5000));
        Assert.Equal(2047, w.Positions.ExactFormattedLineOf(4999));
    }

    [Theory]
    [InlineData(SourceText.WindowBytes)]
    [InlineData(4096)]
    public async Task Offsets_Utf16Source_MapNearTheTop_AndRoundTrip(int windowBytes)
    {
        var text = new StringBuilder("[\n");
        for (int k = 0; k < 3000; k++) text.Append("{\"id\":").Append(k).Append(",\"name\":\"r").Append(k).Append("\"}").Append(k < 2999 ? ",\n" : "\n");
        text.Append("]\n");
        string source = text.ToString();
        using var file = TempFile.WithText(source, Encoding.Unicode);   // with its BOM
        using var doc = LogDocument.Open(file.Path, new LogDocumentOptions { MonitorChanges = false });
        using var dir = new TempFolder();
        using var w = new FormattedCopyWriter(Path.Combine(dir.Path, "c.txt"), trackRecords: false);
        await new JsonFormatter().FormatAsync(new SourceText(doc, 0, windowBytes), w, new FormatOptions(), null,
            TestContext.Current.CancellationToken);
        w.Complete();

        string[] sourceLines = source.Split('\n');
        long OffsetOfLine(int line) => 2 + 2L * sourceLines.Take(line).Sum(l => l.Length + 1);
        Assert.Equal(0, w.Positions.ExactFormattedLineOf(OffsetOfLine(0)));
        foreach (int line in new[] { 1, 1000, 2000 })
        {
            long offset = OffsetOfLine(line);
            long formatted = w.Positions.ExactFormattedLineOf(offset);
            Assert.True(formatted <= 4 * line - 3, $"source line {line} -> formatted {formatted}");   // UTF-8 gives 4 * line - 3
            Assert.True(w.Positions.ExactSourceOffsetOf(formatted) <= offset);
            if (formatted > 0) Assert.True(w.Positions.ExactSourceOffsetOf(formatted - 1) < w.Positions.ExactSourceOffsetOf(formatted));
        }
    }
}
