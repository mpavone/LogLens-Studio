using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests;

public class TempFileTests
{
    [Fact]
    public void WithText_WritesUtf8WithoutBom()
    {
        using var f = TempFile.WithText("a\nb");
        Assert.Equal(new byte[] { (byte)'a', 10, (byte)'b' }, File.ReadAllBytes(f.Path));
        f.Dispose();
        Assert.False(File.Exists(f.Path));
    }
}
