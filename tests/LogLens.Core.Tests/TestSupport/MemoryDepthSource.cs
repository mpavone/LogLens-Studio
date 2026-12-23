using LogLens.Core.Folding;

namespace LogLens.Core.Tests.TestSupport;

/// <summary>An in-memory <see cref="IDepthSource"/> that grows when the test appends depths.</summary>
internal sealed class MemoryDepthSource : IDepthSource
{
    private readonly Lock _gate = new();
    private readonly List<byte> _depths;
    private bool _complete;

    public MemoryDepthSource(params byte[] depths) => _depths = [.. depths];

    public long Count { get { lock (_gate) return _depths.Count; } }

    public bool IsComplete { get { lock (_gate) return _complete; } }

    public event EventHandler? Changed;

    public int Read(long firstLine, Span<byte> into)
    {
        lock (_gate)
        {
            if (firstLine >= _depths.Count) return 0;
            int n = (int)Math.Min(into.Length, _depths.Count - firstLine);
            for (int i = 0; i < n; i++) into[i] = _depths[(int)firstLine + i];
            return n;
        }
    }

    public void Append(params byte[] depths)
    {
        lock (_gate) _depths.AddRange(depths);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Complete()
    {
        lock (_gate) _complete = true;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
