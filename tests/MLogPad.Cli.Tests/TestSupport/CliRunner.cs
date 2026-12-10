using MLogPad.Cli;

namespace MLogPad.Cli.Tests.TestSupport;

internal static class CliRunner
{
    public static (int Exit, string Out, string Err) Run(params string[] args) => RunWithStdin(null, args);

    public static (int Exit, string Out, string Err) RunWithStdin(string? stdin, params string[] args)
    {
        var o = new StringWriter();
        var (exit, err) = RunWithOut(o, stdin, args);
        return (exit, o.ToString(), err);
    }

    /// <summary>Runs with <paramref name="stdout"/> as standard output; returns the exit code and stderr.</summary>
    public static (int Exit, string Err) RunWithOut(TextWriter stdout, string? stdin, params string[] args)
    {
        var e = new StringWriter();
        var console = new CliConsole(stdout, e, new StringReader(stdin ?? ""),
            IsOutputRedirected: true, IsInputRedirected: stdin is not null);
        int exit = CliApp.RunAsync(args, console, CancellationToken.None).GetAwaiter().GetResult();
        return (exit, e.ToString());
    }
}
