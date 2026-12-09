using MLogPad.Core.IO;

namespace MLogPad.Core.Tests;

public class BlockCacheTests
{
    private sealed class CountingSource(byte[] initial) : IByteSource
    {
        private byte[] _data = initial;
        public int Reads;
        public long Length => _data.Length;
        public void Grow(byte[] data) => _data = data;

        public int Read(long offset, Span<byte> destination)
        {
            Reads++;
            if (offset < 0 || offset >= _data.Length) return 0;
            var n = (int)Math.Min(destination.Length, _data.Length - offset);
            _data.AsSpan((int)offset, n).CopyTo(destination);
            return n;
        }
    }

    private static byte[] Seq(int n) => Enumerable.Range(0, n).Select(i => (byte)i).ToArray();

    [Fact]
    public void RepeatedReadHitsInnerOnce()
    {
        var src = new CountingSource(Seq(100));
        var cache = new BlockCache(src, blockSize: 64);
        var buf = new byte[10];
        Assert.Equal(10, cache.Read(10, buf));
        Assert.Equal(10, cache.Read(10, buf));
        Assert.Equal(1, src.Reads);
        Assert.Equal(Seq(100)[10..20], buf);
    }

    [Fact]
    public void ReadSpanningThreeBlocksReturnsCorrectBytes()
    {
        var data = Seq(200);
        var cache = new BlockCache(new CountingSource(data), blockSize: 16);
        var buf = new byte[40];
        Assert.Equal(40, cache.Read(10, buf));
        Assert.Equal(data[10..50], buf);
    }

    [Fact]
    public void LruEvictsLeastRecentlyUsedBlock()
    {
        var src = new CountingSource(Seq(100));
        var cache = new BlockCache(src, blockSize: 16, budgetBytes: 32);
        var buf = new byte[1];
        cache.Read(0, buf); cache.Read(16, buf); cache.Read(32, buf);
        Assert.True(cache.CachedBytes <= 32);
        Assert.Equal(3, src.Reads);
        cache.Read(0, buf);
        Assert.Equal(4, src.Reads);
        Assert.True(cache.CachedBytes <= 32);
    }

    [Fact]
    public void CacheHitPromotesBlockSoItSurvivesEviction()
    {
        var src = new CountingSource(Seq(100));
        var cache = new BlockCache(src, blockSize: 16, budgetBytes: 32);
        var buf = new byte[1];
        cache.Read(0, buf); cache.Read(16, buf);
        cache.Read(0, buf);   // hit: promotes block 0
        cache.Read(32, buf);  // evicts block 1 (LRU), not block 0
        Assert.Equal(3, src.Reads);
        cache.Read(0, buf);
        Assert.Equal(3, src.Reads);
        cache.Read(16, buf);
        Assert.Equal(4, src.Reads);
    }

    [Fact]
    public void InvalidateFromDropsAffectedBlocksOnly()
    {
        var src = new CountingSource(Seq(100));
        var cache = new BlockCache(src, blockSize: 16);
        var buf = new byte[1];
        cache.Read(5, buf); cache.Read(17, buf);
        Assert.Equal(2, src.Reads);
        cache.InvalidateFrom(20);
        cache.Read(5, buf);
        Assert.Equal(2, src.Reads);
        cache.Read(17, buf);
        Assert.Equal(3, src.Reads);
    }

    [Fact]
    public void ShortLastBlockIsReReadAfterGrowth()
    {
        var src = new CountingSource(Seq(20));
        var cache = new BlockCache(src, blockSize: 16);
        var buf = new byte[4];
        Assert.Equal(4, cache.Read(16, buf));
        var grown = Seq(30);
        src.Grow(grown);
        var buf2 = new byte[14];
        Assert.Equal(14, cache.Read(16, buf2));
        Assert.Equal(grown[16..30], buf2);
    }

    [Fact]
    public void ReadAtOrPastEofReturnsZeroAndCachesNothing()
    {
        var cache = new BlockCache(new CountingSource(Seq(20)), blockSize: 16);
        Assert.Equal(0, cache.Read(20, new byte[4]));
        Assert.Equal(0, cache.Read(1000, new byte[4]));
        Assert.Equal(0, cache.CachedBytes);
    }

    [Fact]
    public void BlockLargerThanBudgetIsReturnedButNotRetained()
    {
        var cache = new BlockCache(new CountingSource(Seq(100)), blockSize: 64, budgetBytes: 32);
        var buf = new byte[10];
        Assert.Equal(10, cache.Read(0, buf));
        Assert.Equal(Seq(10), buf);
        Assert.Equal(0, cache.CachedBytes);
    }

    [Fact]
    public void ClearAndSetInnerDropEverything()
    {
        var cache = new BlockCache(new CountingSource(Seq(50)), blockSize: 16);
        cache.Read(0, new byte[1]);
        Assert.True(cache.CachedBytes > 0);
        cache.Clear();
        Assert.Equal(0, cache.CachedBytes);
        cache.Read(0, new byte[1]);
        cache.SetInner(new CountingSource(new byte[] { 9, 8, 7 }));
        Assert.Equal(0, cache.CachedBytes);
        Assert.Equal(3, cache.Length);
        var buf = new byte[3];
        Assert.Equal(3, cache.Read(0, buf));
        Assert.Equal(new byte[] { 9, 8, 7 }, buf);
    }

    [Fact]
    public void ConcurrentReadsAreCorrect()
    {
        var data = Seq(250).Concat(Seq(250)).ToArray();
        var cache = new BlockCache(new CountingSource(data), blockSize: 16, budgetBytes: 64);
        Parallel.For(0, 200, i =>
        {
            var off = (i * 7) % 400;
            var buf = new byte[50];
            var n = cache.Read(off, buf);
            Assert.Equal(data[off..(off + n)], buf[..n]);
        });
    }
}
