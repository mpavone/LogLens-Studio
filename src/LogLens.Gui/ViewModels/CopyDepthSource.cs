using LogLens.Core.Documents;
using LogLens.Core.Folding;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// The depths of a formatted copy as its document shows them: the ".depth" companion (<see cref="DepthFileSource"/>,
/// owned) cut to the lines the copy document has indexed, so that no row, marker or summary names a line the document
/// cannot read yet. The owner calls <see cref="Refresh"/> on each change of the copy document or of the session.
/// All members are thread-safe.
/// </summary>
internal sealed class CopyDepthSource : IDepthSource, IDisposable
{
    private readonly DepthFileSource _file;
    private readonly ITextDocument _doc;
    private long _lastCount = -1;
    private bool _lastComplete;
    private readonly Lock _gate = new();

    /// <param name="depthPath">The copy's ".depth" file; it must exist.</param>
    /// <param name="doc">The copy document; not owned.</param>
    /// <param name="writingEnded">True once the formatter will write no more lines.</param>
    public CopyDepthSource(string depthPath, ITextDocument doc, Func<bool> writingEnded)
    {
        _doc = doc ?? throw new ArgumentNullException(nameof(doc));
        _file = new DepthFileSource(depthPath, writingEnded);
        _file.Changed += OnFileChanged;
    }

    /// <inheritdoc/>
    public long Count => Math.Min(_file.Count, _doc.LineCount);

    /// <inheritdoc/>
    public bool IsComplete
    {
        get
        {
            bool complete = _file.IsComplete;   // before the counts: once complete, the file count is final
            return complete && _doc.LineCount >= _file.Count;
        }
    }

    /// <inheritdoc/>
    public event EventHandler? Changed;

    /// <inheritdoc/>
    public int Read(long firstLine, Span<byte> into)
    {
        long count = Count;
        if (firstLine >= count) return 0;
        return _file.Read(firstLine, into[..(int)Math.Min(into.Length, count - firstLine)]);
    }

    /// <summary>Reads the file length again; raises <see cref="Changed"/> when <see cref="Count"/> or
    /// <see cref="IsComplete"/> changed (the file grew, or the document caught up with it).</summary>
    public void Refresh()
    {
        _file.Refresh();   // raises through OnFileChanged when the file grew
        RaiseIfChanged();
    }

    /// <summary>Closes the file.</summary>
    public void Dispose()
    {
        _file.Changed -= OnFileChanged;
        _file.Dispose();
    }

    private void OnFileChanged(object? sender, EventArgs e) => RaiseIfChanged();

    private void RaiseIfChanged()
    {
        bool complete = IsComplete;
        long count = Count;
        lock (_gate)
        {
            if (count == _lastCount && complete == _lastComplete) return;
            _lastCount = count;
            _lastComplete = complete;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
