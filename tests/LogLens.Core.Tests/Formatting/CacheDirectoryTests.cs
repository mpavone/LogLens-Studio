using LogLens.Core.Formatting;
using LogLens.Core.Tests.TestSupport;

namespace LogLens.Core.Tests.Formatting;

[Collection("CacheDirEnv")]
public class CacheDirectoryTests
{
    [Fact]
    public void CacheDirectory_EnvOverride_And_RemoveStale()
    {
        using var dir = new TempFolder();
        string? previous = Environment.GetEnvironmentVariable(CacheDirectory.EnvironmentVariable);
        Environment.SetEnvironmentVariable(CacheDirectory.EnvironmentVariable, dir.Path);
        try
        {
            Assert.Equal(dir.Path, CacheDirectory.FormattedCopies());
            string old = CacheDirectory.NewCopyPath();
            string fresh = CacheDirectory.NewCopyPath();
            File.WriteAllText(old, "x"); File.WriteAllText(old + ".depth", "x"); File.WriteAllText(old + ".offsets", "x"); File.WriteAllText(fresh, "x");
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
            File.SetLastWriteTimeUtc(old + ".depth", DateTime.UtcNow.AddDays(-2)); File.SetLastWriteTimeUtc(old + ".offsets", DateTime.UtcNow.AddDays(-2));

            Assert.Equal(3, CacheDirectory.RemoveStale(TimeSpan.FromDays(1)));
            Assert.False(File.Exists(old));
            Assert.False(File.Exists(old + ".depth")); Assert.False(File.Exists(old + ".offsets"));
            Assert.True(File.Exists(fresh));
        }
        finally { Environment.SetEnvironmentVariable(CacheDirectory.EnvironmentVariable, previous); }
    }
}
