using MLogPad.Cli;

namespace MLogPad.Cli.Tests.TestSupport;

internal static class CliRunner
{
    public static (int Exit, string Out, string Err) Run(params string[] args) => RunWithStdin(null, args);

    public static (int Exit, string Out, string Err) RunWithStdin(string? stdin, params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var console = new CliConsole(o, e, new StringReader(stdin ?? ""),
            IsOutputRedirected: true, IsInputRedirected: stdin is not null);
        int exit = CliApp.RunAsync(args, console, CancellationToken.None).GetAwaiter().GetResult();
        return (exit, o.ToString(), e.ToString());
    }
}
