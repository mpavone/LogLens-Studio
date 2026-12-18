using LogLens.Core.Documents;

namespace LogLens.Core.Formatting;

/// <summary>
/// JSON Lines formatter: every source line holding more than blanks is one record, formatted as one JSON value.
/// Reads the byte stream through <see cref="SourceText"/> (no line length limit) and splits it at LF, which cannot
/// occur inside a JSON token. Each record starts with <see cref="IFormatSink.BeginRecord"/>; one empty line separates
/// records and belongs to the record before it. A record that does not parse keeps what was written before the
/// error only when its output passed the record buffer (<see cref="RecordBufferBytes"/>), otherwise its lines are
/// dropped; it gets the error line and is then copied unchanged as one line; formatting goes on with the next line.
/// </summary>
public sealed class JsonLinesFormatter : IStreamFormatter
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    public string FormatName => "JSON";

    /// <summary>Formatted bytes of one record held back until it completes (test seam).</summary>
    internal int RecordBufferBytes { get; init; } = 1 << 20;

    /// <summary>Raised once by <see cref="FollowAsync"/> when the source was reloaded, rotated or deleted; the
    /// follow task then completes. Raised on a thread-pool thread.</summary>
    public event EventHandler? SourceReset;

    /// <summary>Formats the whole source; an unterminated last line is a record too.</summary>
    public Task FormatAsync(ITextDocument source, IFormatSink sink, FormatOptions options, IProgress<double>? progress,
        CancellationToken ct) =>
        FormatAsync(source, sink, options, progress, SourceText.WindowBytes, ct);

    /// <summary>Test seam: reads windows of <paramref name="windowBytes"/> source bytes.</summary>
    internal Task FormatAsync(ITextDocument source, IFormatSink sink, FormatOptions options, IProgress<double>? progress,
        int windowBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(options);
        return Task.Run(() =>
        {
            var records = new RecordReader(this, source, sink, options, windowBytes, follow: false);
            records.ReadAvailable(progress, ct);
            records.FinishLastLine(ct);
            progress?.Report(1);
        }, ct);
    }

    /// <summary>Formats the source up to its last LF, reporting progress (1 when done), then formats every line
    /// completed later (append-only), waiting for <see cref="ITextDocument.Changed"/> or a 500 ms poll. An
    /// unterminated last line waits for its LF. Runs until cancelled (ending with
    /// <see cref="OperationCanceledException"/>), or until the source is reloaded, rotated or deleted: then it raises
    /// <see cref="SourceReset"/> and completes.</summary>
    public Task FollowAsync(ITextDocument source, IFormatSink sink, FormatOptions options, IProgress<double>? progress,
        CancellationToken ct) =>
        FollowAsync(source, sink, options, progress, SourceText.WindowBytes, ct);

    /// <summary>Test seam: reads windows of <paramref name="windowBytes"/> source bytes.</summary>
    internal Task FollowAsync(ITextDocument source, IFormatSink sink, FormatOptions options, IProgress<double>? progress,
        int windowBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(options);
        return Task.Run(() => Follow(source, sink, options, progress, windowBytes, ct), ct);
    }

    private async Task Follow(ITextDocument source, IFormatSink sink, FormatOptions options,
        IProgress<double>? progress, int windowBytes, CancellationToken ct)
    {
        using var changed = new SemaphoreSlim(0, 1);
        int reset = 0;
        void OnChanged(object? sender, DocumentChangedEventArgs e)
        {
            switch (e.Kind)
            {
                case DocumentChangeKind.Reloaded or DocumentChangeKind.Rotated or DocumentChangeKind.Deleted:
                    Volatile.Write(ref reset, 1);
                    break;
                case DocumentChangeKind.Appended or DocumentChangeKind.IndexProgress or DocumentChangeKind.IndexCompleted:
                    break;
                default:
                    return;
            }
            try
            {
                changed.Release();
            }
            catch (SemaphoreFullException)
            {
                // A wake-up is already pending.
            }
            catch (ObjectDisposedException)
            {
                // Raised after following ended.
            }
        }

        source.Changed += OnChanged;
        try
        {
            var records = new RecordReader(this, source, sink, options, windowBytes, follow: true);
            records.ReadAvailable(progress, ct);
            progress?.Report(1);
            while (Volatile.Read(ref reset) == 0)
            {
                await changed.WaitAsync(PollInterval, ct).ConfigureAwait(false);
                if (Volatile.Read(ref reset) != 0 || !records.ReadAvailable(null, ct)) break;
            }
            SourceReset?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            source.Changed -= OnChanged;
        }
    }

    /// <summary>The state of one formatting run: the record being read and the line it is on.</summary>
    private sealed class RecordReader
    {
        private const int CopyWindowBytes = 64 * 1024;

        private readonly string _formatName;
        private readonly ITextDocument _document;
        private readonly IFormatSink _sink;
        private readonly SourceText _source;
        private readonly JsonValueWriter _writer;
        private readonly RecordBuffer _buffer;      // the writer's sink: a failed record's lines are dropped
        private readonly bool _follow;
        private byte[]? _scanBuffer;
        private long _scanned;              // follow: raw bytes searched for the last LF so far

        private long _line;                 // 0-based source line being read
        private long _records;
        private bool _inRecord;             // the current line is a record, fed to the writer so far
        private bool _skipping;             // the current line failed and is copied: skip to its LF

        // Where the current line starts: its index in the window (-1: in an earlier window), and for the exact
        // source offset either that offset (UTF-8) or the LF before it as (window offset, ordinal in that window).
        private int _lineIndex;
        private bool _lineBegun;            // bytes of the current line were read in an earlier window
        private long _lineOffset;
        private long _lfWindowOffset = -1;
        private int _lfOrdinal;
        private int _lfsInWindow;

        public RecordReader(JsonLinesFormatter formatter, ITextDocument document, IFormatSink sink,
            FormatOptions options, int windowBytes, bool follow)
        {
            _formatName = formatter.FormatName;
            _document = document;
            _sink = sink;
            _source = new SourceText(document, 0, windowBytes);
            _buffer = new RecordBuffer(sink, formatter.RecordBufferBytes);
            _writer = new JsonValueWriter(_buffer, options.Indent);
            _follow = follow;
            _lineOffset = Math.Max(0, document.Encoding.PreambleLength);
            _scanned = _lineOffset;
            if (follow) _source.ReadLimit = 0;
        }

        /// <summary>Formats what can be read now: everything (one-shot) or up to the last LF (follow). False when
        /// the source got shorter than what was read.</summary>
        public bool ReadAvailable(IProgress<double>? progress, CancellationToken ct)
        {
            if (_follow)
            {
                long length = _document.ByteLength;
                if (length < _scanned) return false;
                _scanBuffer ??= new byte[RawLineFeeds.BufferBytes];
                long end = RawLineFeeds.LastLineEnd(_document, _scanned, length, _scanBuffer);
                _scanned = RawLineFeeds.AlignDown(_document.Encoding, length);
                if (end >= 0) _source.ReadLimit = end;
            }
            while (_source.ReadNext(ct))
            {
                ReadWindow(ct);
                progress?.Report(_source.Progress);
            }
            return true;
        }

        /// <summary>One-shot end: an unterminated last line is a record of its own.</summary>
        public void FinishLastLine(CancellationToken ct)
        {
            if (!_inRecord) return;
            _inRecord = false;
            if (_writer.Finish())
            {
                _buffer.Commit();
                return;
            }
            _buffer.Discard();
            _sink.WriteError(new FormatError(_line, _source.EndOffset, _writer.ErrorMessage!), _formatName);
            CopyLineFromSource(_source.EndOffset, ct);
        }

        private void ReadWindow(CancellationToken ct)
        {
            ReadOnlySpan<byte> span = _source.Window.Span;
            _lfsInWindow = 0;
            _lineIndex = _lineBegun ? -1 : 0;
            int i = 0;
            while (i < span.Length)
            {
                if (_skipping)
                {
                    int skip = span[i..].IndexOf((byte)'\n');
                    if (skip < 0) break;
                    _skipping = false;
                    i = EndLine(i + skip);
                    continue;
                }
                if (!_inRecord)
                {
                    int start = span[i..].IndexOfAnyExcept((byte)' ', (byte)'\t', (byte)'\r');
                    if (start < 0) break;
                    start += i;
                    if (span[start] == '\n')
                    {
                        i = EndLine(start);   // a blank line: no record
                        continue;
                    }
                    BeginRecord(start);
                    i = start;
                }
                int lf = span[i..].IndexOf((byte)'\n');
                int end = lf < 0 ? span.Length : i + lf + 1;
                if (!_writer.Feed(span[i..end], _source.SourceOffsetAt(i), _source.ExactOffsets, out int error))
                {
                    i = Fail(i + error, ct);
                    continue;
                }
                if (lf < 0) break;
                if (!_writer.Finish())
                {
                    i = Fail(i + lf, ct);   // the error is at the line end
                    continue;
                }
                _buffer.Commit();
                _inRecord = false;
                i = EndLine(i + lf);
            }
            _lineBegun = _lineIndex != span.Length;   // false when the window ended with an LF
        }

        private void BeginRecord(int index)
        {
            if (_records > 0) _sink.WriteLine([], 0, _source.SourceOffsetAt(index));
            _sink.BeginRecord(_line);
            _records++;
            _writer.Reset();
            _buffer.Begin();
            _inRecord = true;
        }

        /// <summary>Writes the error line for <c>Window[errorIndex]</c>, copies the current line unchanged and
        /// returns the index to go on from.</summary>
        private int Fail(int errorIndex, CancellationToken ct)
        {
            _inRecord = false;
            _buffer.Discard();
            _sink.WriteError(new FormatError(_line, _source.SourceOffsetAt(errorIndex), _writer.ErrorMessage!),
                _formatName);
            ReadOnlySpan<byte> span = _source.Window.Span;
            int lf = span[errorIndex..].IndexOf((byte)'\n');
            if (lf >= 0 && _lineIndex >= 0)
            {
                lf += errorIndex;
                _sink.CopyRaw(span[_lineIndex..(lf + 1)], _source.SourceOffsetAt(_lineIndex));
                return EndLine(lf);
            }
            CopyLineFromSource(_source.ReadLimit, ct);   // the line does not lie in this window: read it again
            if (lf >= 0) return EndLine(errorIndex + lf);
            _skipping = true;
            return span.Length;
        }

        /// <summary>Copies the current line, read again from its start, up to its LF or <paramref name="limit"/>.</summary>
        private void CopyLineFromSource(long limit, CancellationToken ct)
        {
            long start = _source.ExactOffsets || _lfWindowOffset < 0
                ? _lineOffset
                : RawLineFeeds.AfterLineFeeds(_document, RawLineFeeds.AlignDown(_document.Encoding, _lfWindowOffset),
                    _lfOrdinal, _scanBuffer ??= new byte[RawLineFeeds.BufferBytes]);
            if (start < 0) return;   // the source shrank meanwhile
            var copy = new SourceText(_document, start, CopyWindowBytes) { ReadLimit = limit };
            if (copy.ReadNext(ct)) copy.CopyLineTo(_sink, 0, ct);
        }

        /// <summary>Moves past the LF at <c>Window[lf]</c> to the next line; returns the index after the LF.</summary>
        private int EndLine(int lf)
        {
            _line++;
            _lfsInWindow++;
            _lfWindowOffset = _source.WindowOffset;
            _lfOrdinal = _lfsInWindow;
            _lineIndex = lf + 1;
            _lineOffset = _source.SourceOffsetAt(lf + 1);
            return lf + 1;
        }
    }
}
