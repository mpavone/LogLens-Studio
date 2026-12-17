using System.Diagnostics;
using LogLens.Core.Documents;
using LogLens.Core.Search;

namespace LogLens.Core.Viewing;

/// <summary>
/// Every line of a document matching a query, in document order, appended to <see cref="Results"/> (the rows of the
/// filtered view), up to <see cref="MaxMatchingLines"/>. Shared by the find-all of Studio and the filter of the
/// terminal viewer. With <c>live</c> (follow), lines appended to the document later are searched too: only the lines
/// completed since the last pass, one pass at a time. A reload or rotation makes the results meaningless:
/// <see cref="Reset"/> is raised and the owner starts a new search.
/// </summary>
public sealed class MatchingLineSearch : IDisposable
{
    /// <summary>Most matching lines kept.</summary>
    public const long MaxMatchingLines = 1_000_000;

    /// <summary>Least time between two <see cref="FilteredRowSource.NotifyChanged"/> while the search runs.</summary>
    internal static readonly TimeSpan UpdateInterval = TimeSpan.FromMilliseconds(100);

    private readonly ITextDocument _doc;
    private readonly SearchQuery _query;
    private readonly bool _live;
    private readonly SearchEngine _engine;
    private readonly long _max;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();

    private long _last = -1;            // the last line appended (the lines come in increasing order)
    private long _nextLine;             // live: the first line not searched yet as a complete line
    private bool _liveReady;            // live: the initial search finished uncapped (guarded by _gate)
    private bool _pumping;              // live: a pass is running or queued (guarded by _gate)
    private bool _dirty;                // live: the document grew since the pass started (guarded by _gate)
    private bool _stopped;              // reset raised or disposed (guarded by _gate)
    private bool _capped;               // live: the cap was reached, no more lines are searched (guarded by _gate)

    /// <param name="doc">The document searched.</param>
    /// <param name="query">The query.</param>
    /// <param name="live">Keep searching lines appended later; raise <see cref="Reset"/> on reload or rotation.</param>
    /// <param name="engine">Search engine (test seam).</param>
    /// <param name="maxMatchingLines">The cap (test seam).</param>
    public MatchingLineSearch(ITextDocument doc, SearchQuery query, bool live, SearchEngine? engine = null,
        long maxMatchingLines = MaxMatchingLines)
    {
        _doc = doc ?? throw new ArgumentNullException(nameof(doc));
        _query = query ?? throw new ArgumentNullException(nameof(query));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxMatchingLines);
        _live = live;
        _engine = engine ?? new SearchEngine();
        _max = maxMatchingLines;
        if (live) doc.Changed += OnChanged;
    }

    /// <summary>The matching lines as rows; grows while the search runs.</summary>
    public FilteredRowSource Results { get; } = new();

    /// <summary>Live: the document was reloaded or rotated. The owner discards <see cref="Results"/> and starts a new search.</summary>
    public event EventHandler? Reset;

    /// <summary>
    /// Searches the document, appending each matching line once; <see cref="Results"/> is notified at most every
    /// 100 ms and at the end. Returns true when stopped at the cap. Live, an uncapped search goes on with the lines
    /// appended later.
    /// </summary>
    /// <exception cref="InvalidSearchPatternException">The pattern is not usable.</exception>
    /// <exception cref="OperationCanceledException">Cancelled.</exception>
    public async Task<bool> RunAsync(IProgress<double>? progress, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        ct = linked.Token;
        long completeAtStart = 0;
        if (_live)
        {
            await _doc.WaitForIndexAsync(ct).ConfigureAwait(false);
            completeAtStart = CompleteLines();
        }
        bool capped = await SearchAsync(0, long.MaxValue, progress, ct).ConfigureAwait(false);
        if (_live && !capped)
        {
            lock (_gate)
            {
                _nextLine = completeAtStart;
                _liveReady = true;
                _dirty = true;
            }
            StartPump();
        }
        return capped;
    }

    public void Dispose()
    {
        lock (_gate) _stopped = true;
        if (_live) _doc.Changed -= OnChanged;
        _cts.Cancel();
    }

    /// <summary>Appends the matches on lines [<paramref name="from"/>, <paramref name="below"/>); true when capped.</summary>
    private async Task<bool> SearchAsync(long from, long below, IProgress<double>? progress, CancellationToken ct)
    {
        long notified = Stopwatch.GetTimestamp();
        try
        {
            await foreach (var hit in _engine.FindAllAsync(_doc, _query, from, progress, ct).ConfigureAwait(false))
            {
                if (hit.Line >= below) break;
                if (hit.Line <= _last) continue;
                if (Results.RowCount == _max) return true;
                Results.Append(hit.Line);
                _last = hit.Line;
                if (Stopwatch.GetElapsedTime(notified) >= UpdateInterval)
                {
                    notified = Stopwatch.GetTimestamp();
                    Results.NotifyChanged();
                }
            }
            return false;
        }
        finally
        {
            Results.NotifyChanged();
        }
    }

    /// <summary>Lines of the document that are complete: all but an unterminated last line.</summary>
    private long CompleteLines()
    {
        long count = _doc.LineCount;
        if (count == 0) return 0;
        var last = _doc.GetLine(count - 1, 1);
        return last.ContentEndOffset >= 0 && last.NextLineStart > last.ContentEndOffset ? count : count - 1;
    }

    private void OnChanged(object? sender, DocumentChangedEventArgs e)
    {
        switch (e.Kind)
        {
            case DocumentChangeKind.Appended:
                lock (_gate) _dirty = true;
                StartPump();
                break;
            case DocumentChangeKind.Reloaded:
            case DocumentChangeKind.Rotated:
                lock (_gate)
                {
                    if (_stopped) return;
                    _stopped = true;
                }
                _cts.Cancel();
                Reset?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    private void StartPump()
    {
        lock (_gate)
        {
            if (_pumping || !_liveReady || _stopped || _capped) return;
            _pumping = true;
        }
        _ = Task.Run(PumpAsync);
    }

    /// <summary>Thread pool: searches the lines completed since the last pass until the document stops growing.</summary>
    private async Task PumpAsync()
    {
        var ct = _cts.Token;
        while (true)
        {
            lock (_gate)
            {
                if (!_dirty || _stopped || _capped)
                {
                    _pumping = false;
                    return;
                }
                _dirty = false;
            }
            try
            {
                await _doc.WaitForIndexAsync(ct).ConfigureAwait(false);
                long complete = CompleteLines();
                if (complete <= _nextLine) continue;
                if (await SearchAsync(_nextLine, complete, null, ct).ConfigureAwait(false))
                {
                    lock (_gate) _capped = true;   // no more lines
                    continue;
                }
                _nextLine = complete;
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException
                                           or UnauthorizedAccessException or InvalidOperationException
                                           or ArgumentException or InvalidSearchPatternException)
            {
                // Disposed, reset or the file changed under the pass: the lines stay unsearched until the next growth
                // (or the owner starts a new search after Reset).
            }
        }
    }
}
