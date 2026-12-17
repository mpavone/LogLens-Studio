using System.Text;

namespace LogLens.Cli.Tests.TestSupport;

/// <summary>A temporary UTF-8 log file, deleted on dispose (minimal copy of the Core tests' helper).</summary>
internal sealed class TempLog : IDisposable
{
    public string Path { get; } =
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "loglens-test-" + Guid.NewGuid().ToString("N") + ".log");

    public TempLog(string text) => File.WriteAllBytes(Path, Encoding.UTF8.GetBytes(text));

    public TempLog(byte[] bytes) => File.WriteAllBytes(Path, bytes);

    public void Append(string text)
    {
        using var fs = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        fs.Write(Encoding.UTF8.GetBytes(text));
    }

    public void Dispose()
    {
        try { File.Delete(Path); } catch (IOException) { }
    }
}

internal static class Poll
{
    /// <summary>Polls <paramref name="condition"/> until true or 10 s elapse (then fails).</summary>
    public static async Task UntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting for " + what);
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }
}
