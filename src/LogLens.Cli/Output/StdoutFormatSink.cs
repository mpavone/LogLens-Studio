using System.Text;
using LogLens.Core.Formatting;

namespace LogLens.Cli.Output;

/// <summary>
/// The formatted output of `loglens format`: UTF-8 lines written through a <see cref="LineWriter"/>. Once the writer is
/// stopped (the reader of a pipe went away, or a write failed) every write throws <see cref="OperationCanceledException"/>,
/// which ends the formatter: nothing more is produced. Errors are written into the output as lines (as the formatted
/// copy does) and kept for stderr.
/// </summary>
internal sealed class StdoutFormatSink(LineWriter writer) : IFormatSink
{
    /// <summary>The first errors kept for stderr; JSON Lines can have one per line.</summary>
    public const int KeptErrors = 1000;

    private const int ChunkBytes = 32 * 1024;

    private readonly Decoder _decoder = new UTF8Encoding(false).GetDecoder();
    private readonly char[] _chars = new char[ChunkBytes + 1];
    private readonly List<FormatError> _errors = [];
    private long _linesWritten;

    public long LinesWritten => Volatile.Read(ref _linesWritten);

    public IReadOnlyList<FormatError> Errors => _errors;

    /// <summary>All errors met, including those not kept.</summary>
    public long ErrorCount { get; private set; }

    public void WriteLine(ReadOnlySpan<byte> utf8, int depth, long sourceOffset)
    {
        Decode(utf8, flush: true);
        EndOfLine();
    }

    public void WriteLinePart(ReadOnlySpan<byte> utf8) => Decode(utf8, flush: false);

    public void EndLine(int depth, long sourceOffset)
    {
        Decode([], flush: true);
        EndOfLine();
    }

    /// <summary>The formatter itself writes the empty line that separates JSON Lines records.</summary>
    public void BeginRecord(long sourceLine)
    {
    }

    public void WriteError(FormatError error, string formatName)
    {
        ErrorCount++;
        if (_errors.Count < KeptErrors) _errors.Add(error);
        WriteLine(Encoding.UTF8.GetBytes(error.ToLineText(formatName)), 0, error.SourceOffset);
    }

    public void CopyRaw(ReadOnlySpan<byte> utf8, long sourceOffset)
    {
        while (!utf8.IsEmpty)
        {
            int lf = utf8.IndexOf((byte)'\n');
            ReadOnlySpan<byte> line = lf < 0 ? utf8 : utf8[..lf];
            if (lf >= 0 && !line.IsEmpty && line[^1] == (byte)'\r') line = line[..^1];
            WriteLine(line, 0, sourceOffset);
            int consumed = lf < 0 ? utf8.Length : lf + 1;
            sourceOffset += consumed;
            utf8 = utf8[consumed..];
        }
    }

    private void Decode(ReadOnlySpan<byte> utf8, bool flush)
    {
        ThrowIfStopped();
        do
        {
            var piece = utf8.Length > ChunkBytes ? utf8[..ChunkBytes] : utf8;
            utf8 = utf8[piece.Length..];
            int n = _decoder.GetChars(piece, _chars, flush && utf8.IsEmpty);
            writer.Write(_chars.AsSpan(0, n));
        }
        while (!utf8.IsEmpty);
    }

    private void EndOfLine()
    {
        writer.Write("\n");
        _linesWritten++;
        ThrowIfStopped();
    }

    private void ThrowIfStopped()
    {
        if (writer.IsStopped) throw new OperationCanceledException("The output is closed.");
    }
}
