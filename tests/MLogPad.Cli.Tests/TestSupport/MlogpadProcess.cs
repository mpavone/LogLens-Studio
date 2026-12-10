using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MLogPad.Cli.Tests.TestSupport;

/// <summary>Starts the built `mlogpad` app host (copied next to the test assembly by the project
/// reference) as a real process with redirected standard streams.</summary>
internal static class MlogpadProcess
{
    public static Process Start(IEnumerable<string> args, IDictionary<string, string>? environment = null)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "mlogpad.exe" : "mlogpad");
        Assert.True(File.Exists(exe), $"app host not found: {exe}");
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // The app host must find the runtime this test runs on (it may not be installed globally).
        psi.Environment["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        if (environment is not null)
            foreach (var (k, v) in environment) psi.Environment[k] = v;
        return Process.Start(psi)!;
    }

    /// <summary>Waits for exit; kills the process and fails when it does not exit in time.</summary>
    public static async Task<int> WaitForExitAsync(Process p, TimeSpan timeout, string what)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            p.Kill(entireProcessTree: true);
            Assert.Fail($"mlogpad did not exit within {timeout.TotalSeconds} s: {what}");
        }
        return p.ExitCode;
    }
}
