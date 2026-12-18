using System.Text;
using LogLens.Core.Formatting;

namespace LogLens.Core.Tests.TestSupport;

/// <summary>In-memory <see cref="IFormatSink"/>: keeps every line (text, depth, source offset) unless
/// <paramref name="keepLines"/> is false, in which case only counts, lengths and errors are kept.</summary>
internal sealed class ListSink(bool keepLines = true) : IFormatSink
{
    private readonly MemoryStream _part = new();
    private long _partLength;
    private bool _partOpen;

    public List<string> Lines { get; } = [];
    public List<int> Depths { get; } = [];
    public List<long> Offsets { get; } = [];
    public List<FormatError> Errors { get; } = [];
    /// <summary>The raw chunks given to <see cref="CopyRaw"/>, in order.</summary>
    public List<byte[]> RawChunks { get; } = [];
    /// <summary>The records begun so far (first line = <see cref="LinesWritten"/> at <see cref="BeginRecord"/>).</summary>
    public RecordMap Records { get; } = new();
    public long LinesWritten { get; private set; }
    public long LongestLine { get; private set; }
    /// <summary>Bytes of all lines, one LF each included.</summary>
    public long BytesWritten { get; private set; }
    public int LinePartCalls { get; private set; }

    /// <summary>Called after each line with the new <see cref="LinesWritten"/>.</summary>
    public Action<long>? OnLine { get; set; }

    public void WriteLine(ReadOnlySpan<byte> utf8, int depth, long sourceOffset)
    {
        Assert.False(_partOpen, "WriteLine while a line built from parts is open");
        Add(utf8, utf8.Length, depth, sourceOffset);
    }

    public void WriteLinePart(ReadOnlySpan<byte> utf8)
    {
        LinePartCalls++;
        Assert.False(utf8.Contains((byte)'\n'), "a line part holds an LF");
        _partOpen = true;
        _partLength += utf8.Length;
        if (keepLines) _part.Write(utf8);
    }

    public void EndLine(int depth, long sourceOffset)
    {
        _partOpen = false;
        Add(_part.ToArray(), _partLength, depth, sourceOffset);
        _part.SetLength(0);
        _partLength = 0;
    }

    public void BeginRecord(long sourceLine) => Records.Add(sourceLine, LinesWritten);

    public void WriteError(FormatError error, string formatName)
    {
        Assert.False(_partOpen, "WriteError while a line built from parts is open");
        Errors.Add(error);
        byte[] text = Encoding.UTF8.GetBytes(error.ToLineText(formatName));
        Add(text, text.Length, 0, error.SourceOffset);
    }

    public void CopyRaw(ReadOnlySpan<byte> utf8, long sourceOffset)
    {
        Assert.False(_partOpen, "CopyRaw while a line built from parts is open");
        RawChunks.Add(utf8.ToArray());
        long position = sourceOffset;
        while (!utf8.IsEmpty)
        {
            int lf = utf8.IndexOf((byte)'\n');
            ReadOnlySpan<byte> line = lf < 0 ? utf8 : utf8[..lf];
            if (lf >= 0 && !line.IsEmpty && line[^1] == (byte)'\r') line = line[..^1];
            Add(line, line.Length, 0, position);
            int consumed = lf < 0 ? utf8.Length : lf + 1;
            position += consumed;
            utf8 = utf8[consumed..];
        }
    }

    public string Text => string.Join("\n", Lines);

    private void Add(ReadOnlySpan<byte> utf8, long length, int depth, long sourceOffset)
    {
        if (keepLines)
        {
            Lines.Add(Encoding.UTF8.GetString(utf8));
            Depths.Add(depth);
            Offsets.Add(sourceOffset);
        }
        LongestLine = Math.Max(LongestLine, length);
        BytesWritten += length + 1;
        LinesWritten++;
        Records.UpdateLinesWritten(LinesWritten);
        OnLine?.Invoke(LinesWritten);
    }
}
