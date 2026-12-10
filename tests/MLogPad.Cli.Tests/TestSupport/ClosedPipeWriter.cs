using System.Text;

namespace MLogPad.Cli.Tests.TestSupport;

/// <summary>Standard output that fails every write and flush with <paramref name="error"/>
/// (default: a broken pipe, i.e. the reader went away).</summary>
internal sealed class ClosedPipeWriter(Func<IOException>? error = null) : TextWriter
{
    public int Writes { get; private set; }

    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value) => Fail();
    public override void Write(ReadOnlySpan<char> buffer) => Fail();
    public override void Write(string? value) => Fail();
    public override void Flush() => Fail();
    public override Task FlushAsync() { Fail(); return Task.CompletedTask; }

    private void Fail()
    {
        Writes++;
        throw (error ?? IoErrors.BrokenPipe)();
    }
}
