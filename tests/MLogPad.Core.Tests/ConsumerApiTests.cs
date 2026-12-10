using System.Text;
using MLogPad.Core.Documents;
using MLogPad.Core.IO;
using MLogPad.Core.Text;
using MLogPad.Core.Tests.TestSupport;

namespace MLogPad.Core.Tests;

public class ConsumerApiTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly LogDocumentOptions Manual = new() { MonitorChanges = false };

    [Fact]
    public async Task TryGetLine_OutOfRange_ReturnsFalse()
    {
        using var f = TempFile.WithText("a\nb");
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);

        Assert.False(doc.TryGetLine(5, out var none));
        Assert.Equal(default, none);
        Assert.False(doc.TryGetLine(-1, out _));
        Assert.True(doc.TryGetLine(1, out var t));
        Assert.Equal("b", t.Text);
    }

    [Fact]
    public async Task TryGetLine_AfterReload_DoesNotThrow()
    {
        using var f = TempFile.WithText("a\nb\nc\n");
        using var doc = LogDocument.Open(f.Path, Manual);
        await doc.WaitForIndexAsync(Ct);
        Assert.Equal(3, doc.LineCount);

        f.Truncate(2);
        await doc.CheckForChangesAsync();
        await doc.WaitForIndexAsync(Ct);
        Assert.Equal(1, doc.LineCount);

        Assert.False(doc.TryGetLine(2, out _));
        Assert.True(doc.TryGetLine(0, out var t));
        Assert.Equal("a", t.Text);
    }

    public static TheoryData<LogDocumentOptions> InvalidOptions => new()
    {
        new LogDocumentOptions { BlockSize = 4095 },
        new LogDocumentOptions { ScanBufferSize = 4095 },
        new LogDocumentOptions { CacheBudgetBytes = 65535 },
        new LogDocumentOptions { PollInterval = TimeSpan.Zero },
        new LogDocumentOptions { PollInterval = TimeSpan.FromSeconds(-1) },
        new LogDocumentOptions { LockMode = (LockMode)99 },
    };

    [Theory]
    [MemberData(nameof(InvalidOptions))]
    public void Open_InvalidOptions_Throws(LogDocumentOptions options)
    {
        using var f = TempFile.WithText("a\n");
        Assert.Throws<ArgumentOutOfRangeException>(() => LogDocument.Open(f.Path, options));
    }

    [Theory]
    [InlineData(LockMode.None)]
    [InlineData(LockMode.Detached)]
    public void Open_MissingFile_ThrowsFileNotFound(LockMode mode)
    {
        var path = Path.Combine(Path.GetTempPath(), "mlogpad-tests", Guid.NewGuid().ToString("N") + ".log");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Assert.Throws<FileNotFoundException>(() => LogDocument.Open(path, new LogDocumentOptions { LockMode = mode }));
    }

    [Theory]
    [InlineData(LockMode.None)]
    [InlineData(LockMode.Detached)]
    public void Open_MissingDirectory_ThrowsDirectoryNotFound(LockMode mode)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "x.log");
        Assert.Throws<DirectoryNotFoundException>(() => LogDocument.Open(path, new LogDocumentOptions { LockMode = mode }));
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void Open_AccessDenied_ThrowsUnauthorizedAccess()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix permissions only");
        Assert.SkipWhen(Environment.UserName == "root" || Environment.GetEnvironmentVariable("USER") == "root", "root ignores permissions");
        using var f = TempFile.WithText("a\n");
        File.SetUnixFileMode(f.Path, UnixFileMode.None);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => LogDocument.Open(f.Path, Manual));
        }
        finally
        {
            File.SetUnixFileMode(f.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void FromEncoding_Utf32_Throws()
    {
        Assert.Throws<NotSupportedException>(() => EncodingDetector.FromEncoding(new UTF32Encoding(false, false), []));
        Assert.Throws<NotSupportedException>(() => EncodingDetector.FromEncoding(new UTF32Encoding(true, false), []));
    }

    [Fact]
    public void FromEncoding_Ebcdic_Throws() =>
        Assert.Throws<NotSupportedException>(() => EncodingDetector.FromEncoding(Encoding.GetEncoding(37), []));

    [Fact]
    public void FromEncoding_Utf7_Throws() =>
        Assert.Throws<NotSupportedException>(() => EncodingDetector.FromEncoding(Encoding.GetEncoding(65000), []));

    [Theory]
    [InlineData("iso-8859-1")]
    [InlineData("windows-1252")]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    [InlineData("utf-16BE")]
    public void FromEncoding_Supported_Ok(string name) =>
        Assert.NotNull(EncodingDetector.FromEncoding(Encoding.GetEncoding(name), []).Encoding);
}
