using LogLens.Core.Folding;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Folding;

public class DepthFileSourceTests
{
    [Fact]
    public void DepthFile_ReadsWhatIsFlushed()
    {
        using var f = TempFile.WithBytes([0, 1, 1, 0]);
        using var source = new DepthFileSource(f.Path, () => false);
        int changed = 0;
        source.Changed += (_, _) => changed++;

        Assert.Equal(4, source.Count);
        Span<byte> into = stackalloc byte[8];
        Assert.Equal(3, source.Read(1, into));
        Assert.Equal(new byte[] { 1, 1, 0 }, into[..3].ToArray());

        f.AppendBytes([2, 0]);
        source.Refresh();
        source.Refresh();

        Assert.Equal(6, source.Count);
        Assert.Equal(1, changed);
        Assert.False(source.IsComplete);
    }

    [Fact]
    public void DepthFile_BlockCache_RereadsAGrownLastBlock()
    {
        using var f = TempFile.WithBytes(new byte[70_000]);
        using var source = new DepthFileSource(f.Path, () => false);
        Span<byte> one = stackalloc byte[1];
        Assert.Equal(1, source.Read(69_999, one));

        var more = new byte[10];
        Array.Fill(more, (byte)7);
        f.AppendBytes(more);
        source.Refresh();

        Assert.Equal(1, source.Read(70_005, one));
        Assert.Equal(7, one[0]);
        Assert.Equal(0, source.Read(70_010, one));
    }

    [Fact]
    public void DepthFile_IsCompleteWhenWritingEndedAndAllRead()
    {
        using var f = TempFile.WithBytes([0, 1]);
        bool ended = false;
        using var source = new DepthFileSource(f.Path, () => ended);
        int changed = 0;
        source.Changed += (_, _) => changed++;

        ended = true;
        f.AppendBytes([0]);
        source.Refresh();

        Assert.True(source.IsComplete);
        Assert.Equal(3, source.Count);
        Assert.Equal(1, changed);
    }

    [Fact]
    public void DepthFile_ManyBlocks_ReadsAcrossBlockBoundaries()
    {
        var bytes = new byte[20 * 65_536 + 5];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i % 251);
        using var f = TempFile.WithBytes(bytes);
        using var source = new DepthFileSource(f.Path, () => true);

        var into = new byte[200];
        Assert.Equal(200, source.Read(65_536 - 100, into));
        for (int i = 0; i < 200; i++) Assert.Equal(bytes[65_536 - 100 + i], into[i]);
        Assert.Equal(200, source.Read(5, into));   // an evicted block is read again
        Assert.Equal(bytes[5], into[0]);
        Assert.True(source.IsComplete);
    }

    [Fact]
    public void DepthFile_WriterEndsDuringRefresh_CompleteHasTheFinalCount()
    {
        using var f = TempFile.WithBytes([0, 1]);
        bool armed = false, ended = false;
        // The formatter writes its last bytes and ends between the reads of Refresh: the writer state must be read
        // first, so "complete" never comes with the count from before those bytes.
        using var source = new DepthFileSource(f.Path, () =>
        {
            if (armed && !ended) { f.AppendBytes([1, 0]); ended = true; }
            return ended;
        });

        armed = true;
        source.Refresh();

        Assert.True(source.IsComplete);
        Assert.Equal(4, source.Count);
    }
}
