using System.Runtime.CompilerServices;
using LogLens.Core.Formatting;

namespace LogLens.Gui.Tests.TestSupport;

/// <summary>Formatted copies of the GUI tests go to a temporary folder of this test run, never to the user's cache.</summary>
internal static class TestCacheDirectory
{
    public static string Path { get; } = Directory.CreateTempSubdirectory("loglens-gui-cache-").FullName;

    [ModuleInitializer]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255", Justification = "Test run setup.")]
    internal static void Initialize()
    {
        Environment.SetEnvironmentVariable(CacheDirectory.EnvironmentVariable, Path);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(Path, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        };
    }
}
