namespace MLogPad.Core.IO;

/// <summary>
/// Thread-safe LRU cache of fixed-size blocks over an <see cref="IByteSource"/>.
/// A single lock guards the bookkeeping only: inner reads and copies run outside it, so
/// concurrent readers (parallel search workers) never serialize on I/O. Block data arrays are
/// never written after insertion, which makes copying from them outside the lock safe.
/// Whole blocks of a large read that are not cached are read straight into the destination and
/// not cached, so a bulk scan does not evict the blocks a viewer is using.
/// </summary>
/// <remarks>
/// A miss inserts its block only if no <see cref="InvalidateFrom"/>, <see cref="Clear"/> or
/// <see cref="SetInner"/> happened while it was read (<c>_version</c>), so stale data never enters
/// the cache. One <see cref="Read"/> uses the inner source and length it saw first. A block read
/// shorter than that length promised is never cached (a transient short read must not become
/// a permanent hole).
/// </remarks>
public sealed class BlockCache : IByteSource
{
    private sealed class Block(long index, byte[] data, int length)
    {
        public readonly long Index = index;
        public readonly byte[] Data = data;
        public readonly int Length = length;
    }

    private readonly object _gate = new();
    private readonly int _blockSize;
    private readonly long _budget;
    private readonly Dictionary<long, LinkedListNode<Block>> _map = new();
    private readonly LinkedList<Block> _lru = new(); // first = most recently used
    private IByteSource _inner;
    private long _cachedBytes;
    private long _version; // bumped by every invalidation (under _gate)

    public BlockCache(IByteSource inner, int blockSize = 65536, long budgetBytes = 64L * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(blockSize, 0);
        ArgumentOutOfRangeException.ThrowIfNegative(budgetBytes);
        _inner = inner;
        _blockSize = blockSize;
        _budget = budgetBytes;
    }

    public long Length { get { lock (_gate) return _inner.Length; } }

    public long CachedBytes { get { lock (_gate) return _cachedBytes; } }

    public int Read(long offset, Span<byte> destination)
    {
        if (offset < 0 || destination.IsEmpty) return 0;
        IByteSource inner;
        long version;
        lock (_gate)
        {
            inner = _inner;
            version = _version;
        }
        long innerLength = inner.Length;

        int total = 0;
        while (total < destination.Length && offset < innerLength)
        {
            long index = offset / _blockSize;
            int within = (int)(offset - index * _blockSize);
            var rest = destination[total..];
            Block? block = null;
            int uncachedRun = 0;
            lock (_gate)
            {
                if (version == _version)
                {
                    block = TryGetCurrent(index, within);
                    if (block is null && within == 0)
                    {
                        long wholeBlocks = rest.Length / _blockSize;
                        while (uncachedRun < wholeBlocks && !_map.ContainsKey(index + uncachedRun)) uncachedRun++;
                    }
                }
                else if (within == 0)
                {
                    uncachedRun = rest.Length / _blockSize; // superseded: never cache, read through
                }
            }

            int n;
            if (block is null && uncachedRun > 0)
            {
                int want = uncachedRun * _blockSize;
                n = inner.Read(offset, rest[..want]);
                total += n;
                offset += n;
                if (n < want) break; // EOF
                continue;
            }
            if (block is null)
            {
                var data = new byte[_blockSize];
                long blockStart = index * _blockSize;
                block = new Block(index, data, inner.Read(blockStart, data));
                // A block shorter than the length promised is a failed or racing read (file busy or
                // shrinking): use it for this read only, never cache it.
                bool whole = block.Length >= Math.Min(_blockSize, innerLength - blockStart);
                lock (_gate)
                {
                    if (whole && version == _version) Insert(block);
                }
            }
            if (within >= block.Length) break; // EOF
            n = Math.Min(rest.Length, block.Length - within);
            block.Data.AsSpan(within, n).CopyTo(rest);
            total += n;
            offset += n;
        }
        return total;
    }

    public void InvalidateFrom(long offset)
    {
        lock (_gate)
        {
            _version++;
            var first = Math.Max(0, offset) / _blockSize;
            foreach (var key in _map.Keys.Where(k => k >= first).ToList()) Remove(key);
        }
    }

    public void Clear()
    {
        lock (_gate) ClearCore();
    }

    public void SetInner(IByteSource inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        lock (_gate)
        {
            ClearCore();
            _inner = inner;
        }
    }

    // Caller holds _gate. The cached block if it is current for byte position `needed` within it
    // (promoted to most recently used); a short (EOF) block is stale only if bytes beyond it are needed.
    private Block? TryGetCurrent(long index, int needed)
    {
        if (!_map.TryGetValue(index, out var node)) return null;
        var cached = node.Value;
        if (needed < cached.Length || cached.Length == _blockSize)
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
            return cached;
        }
        Remove(index);
        return null;
    }

    // Caller holds _gate. Adds (or replaces, after a concurrent miss) the block and evicts down to the budget.
    private void Insert(Block block)
    {
        if (block.Length <= 0 || block.Length > _budget) return;
        Remove(block.Index);
        _map[block.Index] = _lru.AddFirst(block);
        _cachedBytes += block.Length;
        while (_cachedBytes > _budget && _lru.Last is { } last) Remove(last.Value.Index);
    }

    private void Remove(long index)
    {
        if (!_map.Remove(index, out var node)) return;
        _lru.Remove(node);
        _cachedBytes -= node.Value.Length;
    }

    private void ClearCore()
    {
        _version++;
        _map.Clear();
        _lru.Clear();
        _cachedBytes = 0;
    }
}
