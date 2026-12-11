using LogGen;
using LogLens.Core.Documents;

namespace LogLens.Benchmarks;

/// <summary>
/// A LogGen log (log4net, seed 1; 1 GiB by default) in <see cref="DataDirectory"/>, read once after writing so
/// it is in the OS cache; deleted on dispose. Each benchmark class creates its own in GlobalSetup.
/// </summary>
public sealed class BenchmarkFile : IDisposable
{
    public const long Size = 1L << 30;

    /// <summary>Options for benchmark documents: no change monitoring (no timer or watcher noise).</summary>
    public static readonly LogDocumentOptions DocumentOptions = new() { MonitorChanges = false };

    private BenchmarkFile(string path, long length)
    {
        Path = path;
        Length = length;
    }

    public string Path { get; }
    public long Length { get; }

    public static BenchmarkFile Create() => Create(Size);

    /// <summary>A LogGen log (log4net, seed 1) of about <paramref name="size"/> bytes.</summary>
    public static BenchmarkFile Create(long size)
    {
        string path = DataDirectory.NewFilePath("bench");
        long length = LogGenerator.GenerateFile(new LogGenOptions { SizeBytes = size, Seed = 1 }, path);
        WarmCache(path);
        return new BenchmarkFile(path, length);
    }

    public void Dispose() => File.Delete(Path);

    private static void WarmCache(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 0);
        var buffer = new byte[1 << 20];
        while (file.Read(buffer) > 0) { }
    }
}
