using LogLens.Core.Text;

namespace LogLens.Core.Tests;

public class LineIndexTests
{
    [Fact]
    public void Empty_HasNoLines()
    {
        var idx = new LineIndex();
        Assert.Equal(0, idx.LineCount);
        Assert.Equal(-1, idx.FindLine(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => idx.GetLineStart(0));
    }

    [Fact]
    public void AppendedStarts_AreReturned()
    {
        var idx = new LineIndex();
        long[] starts = [0, 5, 300, 70_000, 5_000_000_000];
        foreach (var s in starts) idx.Append(s);
        idx.Commit(5_000_000_100, 5, 0);
        Assert.Equal(5, idx.LineCount);
        for (int i = 0; i < starts.Length; i++) Assert.Equal(starts[i], idx.GetLineStart(i));
        Assert.Equal(1, idx.FindLine(299));
        Assert.Equal(2, idx.FindLine(300));
        Assert.Equal(4, idx.FindLine(6_000_000_000));
        Assert.Throws<ArgumentOutOfRangeException>(() => idx.GetLineStart(5));
    }

    [Fact]
    public void FindLine_BeforeFirstStart_ReturnsMinusOne()
    {
        var idx = new LineIndex();
        idx.Append(10);
        idx.Commit(20, 1, 0);
        Assert.Equal(-1, idx.FindLine(9));
        Assert.Equal(0, idx.FindLine(10));
    }

    [Fact]
    public void ManyLines_RoundTrip()
    {
        const int n = 1_000_000;
        var rng = new Random(42);
        var starts = new long[n];
        long pos = 0;
        var idx = new LineIndex();
        for (int i = 0; i < n; i++)
        {
            starts[i] = pos;
            idx.Append(pos);
            pos += rng.Next(1, 20_001);
        }
        idx.Commit(pos, n, 0);
        Assert.Equal(n, idx.LineCount);
        for (int k = 0; k < n; k += 10_007)
        {
            Assert.Equal(starts[k], idx.GetLineStart(k));
            Assert.Equal(k, idx.FindLine(starts[k] + 1));
        }
        Assert.Equal(starts[n - 1], idx.GetLineStart(n - 1));
        Assert.Equal(n - 1, idx.FindLine(starts[n - 1] + 1));
        // Every line start across a segment boundary region too.
        for (int k = 0; k < n; k += 997) Assert.Equal(starts[k], idx.GetLineStart(k));
    }

    [Fact]
    public void LargeGaps_CrossSegmentBoundaries()
    {
        // Gaps of 2^35 encode as 6-byte varints: 400k lines write ~2.4 MB, crossing two 1 MiB
        // segment boundaries. 1 MiB is not a multiple of 6, so varints start in the last 9 bytes
        // of a segment and take the skip-to-next-segment path (padding shows up as extra bytes).
        const int n = 400_000;
        const long gap = 1L << 35;
        var idx = new LineIndex();
        for (long i = 0; i < n; i++) idx.Append(i * gap);
        idx.Commit(n * gap, n, 0);

        long blocks = (n + 63) / 64;
        long varintBytes = idx.ApproximateMemoryBytes - blocks * 16;
        Assert.True(varintBytes > 2 * (1 << 20), "segments were not crossed");
        Assert.True(varintBytes > (n - blocks) * 6, "segment-skip path was not taken");

        for (long i = 0; i < n; i++)
        {
            Assert.Equal(i * gap, idx.GetLineStart(i));
            Assert.Equal(i, idx.FindLine(i * gap + gap / 2));
        }
    }

    [Fact]
    public void Memory_IsUnder4BytesPerLine()
    {
        var idx = new LineIndex();
        for (long i = 0; i < 1_000_000; i++) idx.Append(i * 120);
        idx.Commit(120_000_000, 1_000_000, 0);
        Assert.True(idx.ApproximateMemoryBytes / 1_000_000.0 <= 4);
    }

    [Fact]
    public void Uncommitted_AreInvisible()
    {
        var idx = new LineIndex();
        idx.Append(0); idx.Append(1); idx.Append(2);
        Assert.Equal(0, idx.LineCount);
        Assert.Equal(-1, idx.FindLine(5));
    }

    [Fact]
    public void NonIncreasing_Throws()
    {
        var idx = new LineIndex();
        idx.Append(5);
        Assert.Throws<ArgumentException>(() => idx.Append(5));
        Assert.Throws<ArgumentException>(() => idx.Append(4));
    }

    [Theory]
    [InlineData(10, 6, LineEnding.CrLf)]
    [InlineData(10, 5, LineEnding.Lf)]
    public void DominantLineEnding(long lf, long crlf, LineEnding expected)
    {
        var idx = new LineIndex();
        idx.Commit(0, lf, crlf);
        Assert.Equal(expected, idx.DominantLineEnding);
    }

    [Fact]
    public void Clear_ResetsAndAllowsReuse()
    {
        var idx = new LineIndex();
        for (int i = 0; i < 200; i++) idx.Append(i * 3);
        idx.Commit(600, 200, 0);
        idx.Clear();
        Assert.Equal(0, idx.LineCount);
        Assert.Equal(0, idx.ScannedBytes);
        idx.Append(0); idx.Append(7);
        idx.Commit(10, 2, 0);
        Assert.Equal(7, idx.GetLineStart(1));
    }

    [Fact]
    public void ConcurrentReader_SeesOnlyConsistentPublishedLines()
    {
        var idx = new LineIndex();
        const int n = 400_000;
        bool failed = false;
        var reader = new Thread(() =>
        {
            while (idx.LineCount < n)
            {
                long c = idx.LineCount;
                if (c == 0) continue;
                long k = c - 1;
                if (idx.GetLineStart(k) != k * 10 || idx.FindLine(k * 10 + 5) != k) failed = true;
            }
        });
        reader.Start();
        for (long i = 0; i < n; i++)
        {
            idx.Append(i * 10);
            if (i % 100 == 99) idx.Commit(i * 10, i + 1, 0);
        }
        reader.Join();
        Assert.False(failed);
    }
}
