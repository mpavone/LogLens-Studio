namespace LogLens.Core.Folding;

/// <summary>Depths read from the ".depth" companion of a formatted copy (one byte per line), while the formatter
/// still appends to it. The owner calls <see cref="Refresh"/> whenever the copy document changes.</summary>
public sealed class DepthFileSource : IDepthSource, IDisposable
{
    private const int BlockSize = 64 * 1024;
    private const int MaxBlocks = 16;

    private sealed class Block(long index, byte[] data)
    {
        public long Index { get; } = index;
        public byte[] Data { get; } = data;
        public int Length { get; set; }
    }

    private readonly FileStream _file;
    private readonly Func<bool> _writingEnded;
    private readonly object _gate = new();
    private readonly LinkedList<Block> _lru = new();   // most recently used first
    private readonly Dictionary<long, LinkedListNode<Block>> _blocks = [];
    private long _count;
    private bool _complete;
    private bool _disposed;

    /// <param name="depthPath">The ".depth" file; it must exist.</param>
    /// <param name="writingEnded">True once the formatter will write no more bytes to the file.</param>
    public DepthFileSource(string depthPath, Func<bool> writingEnded)
    {
        ArgumentNullException.ThrowIfNull(depthPath);
        _writingEnded = writingEnded ?? throw new ArgumentNullException(nameof(writingEnded));
        _file = new FileStream(depthPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1, FileOptions.RandomAccess);
        Refresh();
    }

    /// <inheritdoc/>
    public long Count { get { lock (_gate) return _count; } }

    /// <inheritdoc/>
    public bool IsComplete { get { lock (_gate) return _complete; } }

    /// <inheritdoc/>
    public event EventHandler? Changed;

    /// <summary>Reads the file length and the writer state; raises <see cref="Changed"/> only when
    /// <see cref="Count"/> grew or the source became complete.</summary>
    public void Refresh()
    {
        bool changed;
        bool ended = _writingEnded();   // before the length: once the writer ended, the length read after is final
        lock (_gate)
        {
            if (_disposed) return;
            long length = _file.Length;
            changed = length > _count;
            _count = Math.Max(_count, length);
            bool complete = _complete || (ended && _count == length);
            changed |= complete != _complete;
            _complete = complete;
        }
        if (changed) Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc/>
    public int Read(long firstLine, Span<byte> into)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(firstLine);
        lock (_gate)
        {
            if (_disposed || firstLine >= _count) return 0;
            int n = (int)Math.Min(into.Length, _count - firstLine);
            int done = 0;
            while (done < n)
            {
                long pos = firstLine + done;
                var block = GetBlock(pos / BlockSize);
                int offset = (int)(pos % BlockSize);
                int take = Math.Min(n - done, block.Length - offset);
                if (take <= 0) break;   // the file is shorter than it was (truncated under us)
                block.Data.AsSpan(offset, take).CopyTo(into[done..]);
                done += take;
            }
            return done;
        }
    }

    /// <summary>Closes the file.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _blocks.Clear();
            _lru.Clear();
        }
        _file.Dispose();
    }

    /// <summary>The block with index <paramref name="index"/>, re-read when it was cached shorter than it can be now.
    /// Called under the gate.</summary>
    private Block GetBlock(long index)
    {
        int wanted = (int)Math.Min(BlockSize, _count - index * BlockSize);
        if (_blocks.TryGetValue(index, out var node))
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
            if (node.Value.Length >= wanted) return node.Value;
            node.Value.Length = ReadInto(index, node.Value.Data, wanted);
            return node.Value;
        }
        var block = new Block(index, new byte[BlockSize]);
        block.Length = ReadInto(index, block.Data, wanted);
        _blocks[index] = _lru.AddFirst(block);
        if (_lru.Count > MaxBlocks)
        {
            _blocks.Remove(_lru.Last!.Value.Index);
            _lru.RemoveLast();
        }
        return block;
    }

    private int ReadInto(long index, byte[] data, int wanted)
    {
        _file.Position = index * BlockSize;
        int total = 0;
        while (total < wanted)
        {
            int n = _file.Read(data, total, wanted - total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}
