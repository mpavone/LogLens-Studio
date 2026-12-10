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

    [Fact]
    public async Task BrokenPipe_Stops_NoWriteError_AndIsSwallowed()
    {
        var w = new LineWriter(new TestSupport.ClosedPipeWriter());
        w.WriteLine("x");
        Assert.True(w.IsStopped);
        Assert.Null(w.WriteError);
        w.WriteLine("y");
        await w.FlushAsync();
        await w.DisposeAsync();
    }

    [Fact]
    public async Task OtherIOException_StopsOutput_AndIsReportedAsWriteError()
    {
        var target = new TestSupport.ClosedPipeWriter(TestSupport.IoErrors.DiskFull);
        var w = new LineWriter(target);
        w.WriteLine("x");
        Assert.True(w.IsStopped); // stop producing either way
        Assert.NotNull(w.WriteError);
        Assert.Equal("No space left on device", w.WriteError!.Message);
        int writes = target.Writes;
        w.WriteLine("y");
        await w.FlushAsync();
        Assert.Equal(writes, target.Writes);
    }

    [Theory]
    [InlineData(32, true)]   // EPIPE (Linux, macOS)
    [InlineData(28, false)]  // ENOSPC
    [InlineData(5, false)]   // EIO
    public void IsBrokenPipe_Unix(int hresult, bool expected)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix errno values");
        Assert.Equal(expected, LineWriter.IsBrokenPipe(new IOException("x", hresult)));
    }

    [Theory]
    [InlineData(unchecked((int)0x8007006D), true)]   // ERROR_BROKEN_PIPE
    [InlineData(unchecked((int)0x800700E8), true)]   // ERROR_NO_DATA
    [InlineData(unchecked((int)0x80070070), false)]  // ERROR_DISK_FULL
    public void IsBrokenPipe_Windows(int hresult, bool expected)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows error codes");
        Assert.Equal(expected, LineWriter.IsBrokenPipe(new IOException("x", hresult)));
    }
}
