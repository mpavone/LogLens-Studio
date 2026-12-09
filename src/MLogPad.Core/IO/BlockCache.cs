namespace MLogPad.Core.IO;

/// <summary>
/// Thread-safe LRU cache of fixed-size blocks over an <see cref="IByteSource"/>.
/// A single lock guards the LRU bookkeeping and is also held during inner I/O
/// (deliberate simplicity: concurrent readers serialize on cache misses).
/// </summary>
public sealed class BlockCache : IByteSource
{
    private sealed class Block(long index, byte[] data, int length)
    {
        public readonly long Index = index;
        public readonly byte[] Data = data;
        public int Length = length;
    }

    private readonly object _gate = new();
    private readonly int _blockSize;
    private readonly long _budget;
    private readonly Dictionary<long, LinkedListNode<Block>> _map = new();
    private readonly LinkedList<Block> _lru = new(); // first = most recently used
    private IByteSource _inner;
    private long _cachedBytes;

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
        lock (_gate)
        {
            var total = 0;
            var innerLength = _inner.Length;
            while (total < destination.Length && offset < innerLength)
            {
                var index = offset / _blockSize;
                var within = (int)(offset - index * _blockSize);
                var block = GetBlock(index, within);
                if (within >= block.Length) break; // EOF
                var n = Math.Min(destination.Length - total, block.Length - within);
                block.Data.AsSpan(within, n).CopyTo(destination[total..]);
                total += n;
                offset += n;
            }
            return total;
        }
    }

    public void InvalidateFrom(long offset)
    {
        lock (_gate)
        {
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

    // Caller holds _gate. Returns a block that is current for byte position `needed` within it.
    private Block GetBlock(long index, int needed)
    {
        if (_map.TryGetValue(index, out var node))
        {
            var cached = node.Value;
            // A short (EOF) block is stale only if the caller needs bytes beyond it.
            if (needed < cached.Length || cached.Length == _blockSize)
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return cached;
            }
            Remove(index);
        }

        var data = new byte[_blockSize];
        var length = _inner.Read(index * _blockSize, data);
        var block = new Block(index, data, length);
        if (length > 0 && length <= _budget)
        {
            _map[index] = _lru.AddFirst(block);
            _cachedBytes += length;
            while (_cachedBytes > _budget && _lru.Last is { } last) Remove(last.Value.Index);
        }
        return block;
    }

    private void Remove(long index)
    {
        if (!_map.Remove(index, out var node)) return;
        _lru.Remove(node);
        _cachedBytes -= node.Value.Length;
    }

    private void ClearCore()
    {
        _map.Clear();
        _lru.Clear();
        _cachedBytes = 0;
    }
}
