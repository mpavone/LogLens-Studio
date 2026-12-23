using LogLens.Core.Documents;

namespace LogLens.Core.Folding;

/// <summary>Depths of the lines of a YAML document, from their indentation, found by a background scan that goes on
/// with the lines appended later. A list item ("- ") counts its indentation as indent + 1. Blank and comment lines
/// take the depth of the next content line. Blank and comment lines at the end of the document, when the scan catches
/// up with it, are published with depth 0 so that every line has a depth; a later append after them does not revise
/// that depth. A reload or rotation stops the scan (no line of the new content is stored): the owner makes a new
/// index.</summary>
public sealed class YamlDepthIndex : IDepthSource, IDisposable
{
    private const int ChunkSize = 64 * 1024;
    private const int MaxLineBytes = 1024;
    private const int NotifyEvery = 64 * 1024;

    private readonly ITextDocument _doc;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private readonly List<byte[]> _chunks = [];
    private readonly List<int> _stack = [];      // indentations of the open levels (scan thread only)
    private long _count;                         // guarded by _gate
    private bool _complete;                      // guarded by _gate
    private bool _pumping;                       // guarded by _gate
    private bool _dirty;                         // guarded by _gate
    private bool _stopped;                       // guarded by _gate
    private long _nextLine;                      // the next line to scan (scan thread only)
    private long _held;                          // blank or comment lines waiting for the next content line (scan thread only)

    private YamlDepthIndex(ITextDocument doc) => _doc = doc;

    /// <summary>Starts scanning <paramref name="doc"/>.</summary>
    public static YamlDepthIndex Start(ITextDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var index = new YamlDepthIndex(doc);
        doc.Changed += index.OnChanged;
        lock (index._gate) { index._dirty = true; index._pumping = true; }
        _ = Task.Run(index.PumpAsync);
        return index;
    }

    /// <summary>Completes when the scan first caught up with the end of the indexed document, or stopped (reload,
    /// rotation, disposal, a read failure).</summary>
    public Task Completion => _completion.Task;

    /// <inheritdoc/>
    public long Count { get { lock (_gate) return _count; } }

    /// <summary>True when the scan has caught up with the document and the document's index is complete; false again
    /// as soon as an append arrives, until the new lines are counted.</summary>
    public bool IsComplete { get { lock (_gate) return _complete; } }

    /// <inheritdoc/>
    public event EventHandler? Changed;

    /// <inheritdoc/>
    public int Read(long firstLine, Span<byte> into)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(firstLine);
        lock (_gate)
        {
            if (firstLine >= _count) return 0;
            int n = (int)Math.Min(into.Length, _count - firstLine);
            for (int done = 0; done < n;)
            {
                long pos = firstLine + done;
                int offset = (int)(pos % ChunkSize);
                int take = Math.Min(n - done, ChunkSize - offset);
                _chunks[(int)(pos / ChunkSize)].AsSpan(offset, take).CopyTo(into[done..]);
                done += take;
            }
            return n;
        }
    }

    /// <summary>Stops the scan.</summary>
    public void Dispose()
    {
        Stop();
        _doc.Changed -= OnChanged;
        _cts.Cancel();
    }

    private void Stop()
    {
        lock (_gate) _stopped = true;
        _completion.TrySetResult();
    }

    private void OnChanged(object? sender, DocumentChangedEventArgs e)
    {
        switch (e.Kind)
        {
            case DocumentChangeKind.Appended:
                lock (_gate)
                {
                    if (_stopped) return;
                    _dirty = true;
                    _complete = false;
                    if (_pumping) return;
                    _pumping = true;
                }
                _ = Task.Run(PumpAsync);
                break;
            case DocumentChangeKind.Reloaded:
            case DocumentChangeKind.Rotated:
                _cts.Cancel();
                Stop();
                break;
        }
    }

    /// <summary>Thread pool: scans the lines indexed since the last pass until the document stops growing.</summary>
    private async Task PumpAsync()
    {
        var ct = _cts.Token;
        while (true)
        {
            lock (_gate)
            {
                if (!_dirty || _stopped) { _pumping = false; return; }
                _dirty = false;
            }
            try
            {
                await _doc.WaitForIndexAsync(ct).ConfigureAwait(false);
                ScanAvailable(ct);
                _completion.TrySetResult();
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException
                                           or UnauthorizedAccessException or InvalidOperationException
                                           or ArgumentException)
            {
                // Disposed, reloaded or the file changed under the scan: the lines stay unscanned.
                lock (_gate) { _stopped = true; _pumping = false; }
                _completion.TrySetResult();
                return;
            }
        }
    }

    private void ScanAvailable(CancellationToken ct)
    {
        long sinceNotify = 0;
        long end = _doc.LineCount;
        while (_nextLine < end)
        {
            ct.ThrowIfCancellationRequested();
            if (!_doc.TryGetLine(_nextLine, out var line, MaxLineBytes)) break;
            _nextLine++;
            Classify(line.Text);
            if (++sinceNotify >= NotifyEvery)
            {
                sinceNotify = 0;
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
        if (_held > 0) Add(0, _held);   // the end of the document so far: nothing to attach them to
        _held = 0;
        lock (_gate) _complete = _nextLine >= end && _doc.IsIndexComplete;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Classify(string text)
    {
        int indent = 0;
        while (indent < text.Length && text[indent] is ' ' or '\t') indent++;
        if (indent == text.Length || text[indent] == '#') { _held++; return; }
        var rest = text.AsSpan(indent);
        if (indent == 0 && (rest.StartsWith("---") || rest.StartsWith("...")) && (rest.Length == 3 || rest[3] is ' ' or '\t'))
        {
            _stack.Clear();
            Add(0, _held + 1);
            _held = 0;
            return;
        }
        if (rest[0] == '-' && (rest.Length == 1 || rest[1] is ' ' or '\t')) indent++;
        while (_stack.Count > 0 && _stack[^1] >= indent) _stack.RemoveAt(_stack.Count - 1);
        int depth = Math.Min(_stack.Count, 255);
        _stack.Add(indent);
        Add((byte)depth, _held + 1);
        _held = 0;
    }

    /// <summary>Appends <paramref name="times"/> bytes of <paramref name="depth"/>.</summary>
    private void Add(byte depth, long times)
    {
        lock (_gate)
        {
            if (_stopped) throw new OperationCanceledException();
            for (long i = 0; i < times; i++)
            {
                if (_count % ChunkSize == 0 && _count / ChunkSize == _chunks.Count) _chunks.Add(new byte[ChunkSize]);
                _chunks[(int)(_count / ChunkSize)][(int)(_count % ChunkSize)] = depth;
                _count++;
            }
        }
    }
}
