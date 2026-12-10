using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MLogPad.Cli.Tests.TestSupport;

/// <summary>Starts the built `mlogpad` app host (copied next to the test assembly by the project
/// reference) as a real process with redirected standard streams.</summary>
internal static class MlogpadProcess
{
    public static string ExePath
    {
        get
        {
            var exe = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "mlogpad.exe" : "mlogpad");
            Assert.True(File.Exists(exe), $"app host not found: {exe}");
            return exe;
        }
    }

    private static string DotnetRoot =>
        Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));

    /// <summary>Runs <paramref name="script"/> with `bash -c` in <paramref name="workDir"/>; the shell
    /// variable $MLOGPAD is the app host. Returns the exit code and stderr.</summary>
    public static async Task<(int Exit, string Err)> RunShellAsync(string script, string workDir, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo("bash")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = workDir,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        psi.Environment["MLOGPAD"] = ExePath;
        psi.Environment["DOTNET_ROOT"] = DotnetRoot;
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        await p.StandardOutput.ReadToEndAsync();
        int exit = await WaitForExitAsync(p, timeout, script);
        return (exit, await err);
    }

    public static Process Start(IEnumerable<string> args, IDictionary<string, string>? environment = null)
    {
        var psi = new ProcessStartInfo(ExePath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // The app host must find the runtime this test runs on (it may not be installed globally).
        psi.Environment["DOTNET_ROOT"] = DotnetRoot;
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
