using System.Text;

namespace MLogPad.Cli.Tests.TestSupport;

/// <summary>Standard output whose reader went away: every write and flush fails like EPIPE.</summary>
internal sealed class ClosedPipeWriter : TextWriter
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
        throw new IOException("Broken pipe");
    }
}
