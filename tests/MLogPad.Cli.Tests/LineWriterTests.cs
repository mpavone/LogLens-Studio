using System.Text;
using MLogPad.Cli.Output;

namespace MLogPad.Cli.Tests;

public class LineWriterTests
{
    [Fact]
    public async Task WriteLine_UsesLfOnly()
    {
        var sw = new StringWriter { NewLine = "\r\n" };
        await using (var w = new LineWriter(sw))
        {
            w.WriteLine("a");
            w.Write("b");
            w.WriteLine("c");
        }
        Assert.Equal("a\nbc\n", sw.ToString());
    }

    private sealed class ThrowingWriter : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value) => throw new IOException("broken pipe");
        public override void Write(ReadOnlySpan<char> buffer) => throw new IOException("broken pipe");
        public override void Flush() => throw new IOException("broken pipe");
        public override Task FlushAsync() => throw new IOException("broken pipe");
    }

    [Fact]
    public async Task IOException_SetsPipeClosed_AndIsSwallowed()
    {
        var w = new LineWriter(new ThrowingWriter());
        w.WriteLine("x");
        Assert.True(w.PipeClosed);
        w.WriteLine("y");
        await w.FlushAsync();
        await w.DisposeAsync();
    }
}
