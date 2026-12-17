using System.Text;

namespace LogLens.Core.Formatting;

/// <summary>
/// Writes the formatted copy (UTF-8, LF) and its ".depth" companion (one byte per line). One formatter thread
/// writes; flushing happens at 64 KiB buffered or 50 ms after the last flush, also while the formatter is blocked.
/// </summary>
public sealed class FormattedCopyWriter : IFormatSink, IDisposable
{
    private const int FlushBytes = 64 * 1024;
    private const int FlushMilliseconds = 50;

    private readonly object _gate = new();
    private readonly FileStream _text;
    private readonly FileStream _depths;
    private readonly MemoryStream _textBuffer = new();
    private readonly MemoryStream _depthBuffer = new();
    private readonly List<FormatError> _errors = [];
    private readonly Timer _timer;
    private long _linesWritten;
    private long _lastFlushTicks = Environment.TickCount64;
    private bool _disposed;

    public FormattedCopyWriter(string copyPath, bool trackRecords)
    {
        _text = new FileStream(copyPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _depths = new FileStream(copyPath + ".depth", FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        Records = trackRecords ? new RecordMap() : null;
        _timer = new Timer(_ => FlushIfDue(), null, FlushMilliseconds, FlushMilliseconds);
    }

    public PositionMap Positions { get; } = new();
    public RecordMap? Records { get; }

    public long LinesWritten => Volatile.Read(ref _linesWritten);

    public IReadOnlyList<FormatError> Errors
    {
        get { lock (_gate) return _errors.ToArray(); }
    }

    public void WriteLine(ReadOnlySpan<byte> utf8, int depth, long sourceOffset)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            AppendLine(utf8, depth, sourceOffset);
            FlushIfNeeded();
        }
    }

    public void BeginRecord(long sourceLine)
    {
        lock (_gate) Records?.Add(sourceLine, _linesWritten);
    }

    public void WriteError(FormatError error, string formatName)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(error.ToLineText(formatName));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _errors.Add(error);
            AppendLine(bytes, 0, error.SourceOffset);
            FlushIfNeeded();
        }
    }

    public void CopyRaw(ReadOnlySpan<byte> utf8, long sourceOffset)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            long position = sourceOffset;
            while (!utf8.IsEmpty)
            {
                int lf = utf8.IndexOf((byte)'\n');
                ReadOnlySpan<byte> line = lf < 0 ? utf8 : utf8[..lf];
                AppendLine(line, 0, position);
                int consumed = lf < 0 ? utf8.Length : lf + 1;
                position += consumed;
                utf8 = utf8[consumed..];
            }
            FlushIfNeeded();
        }
    }

    public void Complete()
    {
        lock (_gate)
        {
            if (!_disposed) Flush();
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        lock (_gate)
        {
            if (_disposed) return;
            try { Flush(); }
            finally
            {
                _disposed = true;
                _text.Dispose();
                _depths.Dispose();
            }
        }
    }

    private void AppendLine(ReadOnlySpan<byte> utf8, int depth, long sourceOffset)
    {
        Positions.Observe(_linesWritten, sourceOffset);
        _textBuffer.Write(utf8);
        _textBuffer.WriteByte((byte)'\n');
        _depthBuffer.WriteByte((byte)Math.Clamp(depth, 0, 255));
        long lines = ++_linesWritten;
        Records?.UpdateLinesWritten(lines);
    }

    private void FlushIfNeeded()
    {
        if (_textBuffer.Length >= FlushBytes || Environment.TickCount64 - _lastFlushTicks >= FlushMilliseconds) Flush();
    }

    private void FlushIfDue()
    {
        lock (_gate)
        {
            if (!_disposed && _textBuffer.Length > 0 && Environment.TickCount64 - _lastFlushTicks >= FlushMilliseconds) Flush();
        }
    }

    private void Flush()
    {
        _lastFlushTicks = Environment.TickCount64;
        if (_textBuffer.Length == 0) return;
        _depthBuffer.Position = 0;
        _depths.Write(_depthBuffer.GetBuffer(), 0, (int)_depthBuffer.Length);
        _depths.Flush();
        _text.Write(_textBuffer.GetBuffer(), 0, (int)_textBuffer.Length);
        _text.Flush();
        _textBuffer.SetLength(0);
        _depthBuffer.SetLength(0);
    }
}
