using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text;

namespace LogLens.Core.Formatting;

/// <summary>
/// Writes the formatted copy (UTF-8, LF) and its ".depth" companion (one byte per line) and its ".offsets" companion (one source-offset delta varint per line). One formatter thread
/// writes; flushing happens at 64 KiB buffered or 50 ms after the last flush, also while the formatter is blocked.
/// </summary>
public sealed class FormattedCopyWriter : IFormatSink, IDisposable
{
    private const int FlushBytes = 64 * 1024;
    private const int FlushMilliseconds = 50;

    private readonly object _gate = new();
    private readonly Stream _text;
    private readonly Stream _depths;
    private readonly Stream _offsets;
    private readonly MemoryStream _textBuffer = new();
    private readonly MemoryStream _depthBuffer = new();
    private readonly MemoryStream _offsetBuffer = new();
    private long _offsetBytes;      // bytes appended to the .offsets file so far, buffered ones included
    private long _previousOffset;   // source offset of the last line, the base of the next delta
    private readonly List<FormatError> _errors = [];   // the first KeptErrors only
    private long _errorCount;
    private readonly Timer _timer;
    private long _linesWritten;
    private long _lastFlushTicks = Environment.TickCount64;
    private bool _disposed;
    private Exception? _failure;   // first I/O failure; once set nothing more is written
    private bool _partOpen;         // debug check: a line built from WriteLinePart pieces is open

    public FormattedCopyWriter(string copyPath, bool trackRecords)
        : this(
            () => new FileStream(copyPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
            () => new FileStream(copyPath + ".depth", FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
            () => new FileStream(copyPath + ".offsets", FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
            trackRecords, copyPath + ".offsets")
    {
    }

    internal FormattedCopyWriter(Func<Stream> openText, Func<Stream> openDepths, Func<Stream> openOffsets, bool trackRecords,
        string? offsetsPath = null)
    {
        Positions = new PositionMap(offsetsPath);
        _text = openText();
        try { _depths = openDepths(); }
        catch { _text.Dispose(); throw; }
        try { _offsets = openOffsets(); }
        catch { _text.Dispose(); _depths.Dispose(); throw; }
        Records = trackRecords ? new RecordMap() : null;
        _timer = new Timer(_ => FlushIfDue(), null, FlushMilliseconds, FlushMilliseconds);
    }

    public PositionMap Positions { get; }
    public RecordMap? Records { get; }

    public long LinesWritten => Volatile.Read(ref _linesWritten);

    /// <summary>The number of errors <see cref="Errors"/> keeps at most (JSON Lines writes one per bad line).</summary>
    public const int KeptErrors = 1000;

    /// <summary>The number of errors written so far.</summary>
    public long ErrorCount => Volatile.Read(ref _errorCount);

    /// <summary>The first <see cref="KeptErrors"/> errors written so far (every error is a "⚠ " line of the copy).</summary>
    public IReadOnlyList<FormatError> Errors
    {
        get { lock (_gate) return _errors.ToArray(); }
    }

    public void WriteLine(ReadOnlySpan<byte> utf8, int depth, long sourceOffset)
    {
        lock (_gate)
        {
            ThrowIfUnusable();
            Debug.Assert(!_partOpen, "WriteLine while a line built from parts is open");
            AppendLine(utf8, depth, sourceOffset);
            FlushIfNeeded();
        }
    }

    public void WriteLinePart(ReadOnlySpan<byte> utf8)
    {
        lock (_gate)
        {
            ThrowIfUnusable();
            Debug.Assert(!utf8.Contains((byte)'\n'), "a line part holds an LF");
            _partOpen = true;
            _textBuffer.Write(utf8);
            FlushIfNeeded();
        }
    }

    public void EndLine(int depth, long sourceOffset)
    {
        lock (_gate)
        {
            ThrowIfUnusable();
            _partOpen = false;
            AppendLine([], depth, sourceOffset);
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
            ThrowIfUnusable();
            Debug.Assert(!_partOpen, "WriteError while a line built from parts is open");
            if (_errors.Count < KeptErrors) _errors.Add(error);
            Volatile.Write(ref _errorCount, _errorCount + 1);
            AppendLine(bytes, 0, error.SourceOffset);
            FlushIfNeeded();
        }
    }

    public void CopyRaw(ReadOnlySpan<byte> utf8, long sourceOffset)
    {
        lock (_gate)
        {
            ThrowIfUnusable();
            Debug.Assert(!_partOpen, "CopyRaw while a line built from parts is open");
            long position = sourceOffset;
            while (!utf8.IsEmpty)
            {
                int lf = utf8.IndexOf((byte)'\n');
                ReadOnlySpan<byte> line = lf < 0 ? utf8 : utf8[..lf];
                if (lf >= 0 && !line.IsEmpty && line[^1] == (byte)'\r') line = line[..^1];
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
            ThrowIfFailed();
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Flush();
            try { _text.Dispose(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            try { _depths.Dispose(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            try { _offsets.Dispose(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private void AppendLine(ReadOnlySpan<byte> utf8, int depth, long sourceOffset)
    {
        Positions.Observe(_linesWritten, sourceOffset, _offsetBytes);
        _offsetBytes += WriteZigzag(_offsetBuffer, sourceOffset - _previousOffset);
        _previousOffset = sourceOffset;
        _textBuffer.Write(utf8);
        _textBuffer.WriteByte((byte)'\n');
        _depthBuffer.WriteByte((byte)Math.Clamp(depth, 0, 255));
        long lines = ++_linesWritten;
        Records?.UpdateLinesWritten(lines);
    }

    /// <summary>Appends the zigzag LEB128 varint of <paramref name="value"/>; returns its length in bytes.</summary>
    private static int WriteZigzag(Stream to, long value)
    {
        ulong v = (ulong)((value << 1) ^ (value >> 63));
        int length = 1;
        while (v >= 0x80)
        {
            to.WriteByte((byte)(v | 0x80));
            v >>= 7;
            length++;
        }
        to.WriteByte((byte)v);
        return length;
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

    private void ThrowIfUnusable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfFailed();
    }

    private void ThrowIfFailed()
    {
        if (_failure is { } failure) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    /// <summary>Writes the buffers out. An I/O failure is latched (rethrown by the next write or Complete) and the
    /// buffers are dropped, so no buffer is ever written twice and the .depth file stays in step.</summary>
    private void Flush()
    {
        _lastFlushTicks = Environment.TickCount64;
        if (_textBuffer.Length == 0) return;
        try
        {
            if (_failure is null)
            {
                _offsets.Write(_offsetBuffer.GetBuffer(), 0, (int)_offsetBuffer.Length);
                _offsets.Flush();
                _depths.Write(_depthBuffer.GetBuffer(), 0, (int)_depthBuffer.Length);
                _depths.Flush();
                _text.Write(_textBuffer.GetBuffer(), 0, (int)_textBuffer.Length);
                _text.Flush();
                Positions.MarkFlushed(_linesWritten);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _failure = ex;
        }
        finally
        {
            _textBuffer.SetLength(0);
            _depthBuffer.SetLength(0);
            _offsetBuffer.SetLength(0);
        }
    }
}
