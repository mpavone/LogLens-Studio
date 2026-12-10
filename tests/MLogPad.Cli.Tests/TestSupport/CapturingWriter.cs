using System.Text;

namespace MLogPad.Cli.Tests.TestSupport;

/// <summary>An in-memory writer that may be read (<see cref="ToString"/>) while another thread writes.</summary>
internal sealed class CapturingWriter : TextWriter
{
    private readonly StringBuilder _text = new();
    private readonly Lock _lock = new();

    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value)
    {
        lock (_lock) _text.Append(value);
    }

    public override void Write(ReadOnlySpan<char> buffer)
    {
        lock (_lock) _text.Append(buffer);
    }

    public override void Write(string? value)
    {
        lock (_lock) _text.Append(value);
    }

    public override void WriteLine(string? value)
    {
        lock (_lock) _text.Append(value).Append(CoreNewLine);
    }

    public override string ToString()
    {
        lock (_lock) return _text.ToString();
    }
}
