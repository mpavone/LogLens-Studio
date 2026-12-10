using System.CommandLine;
using MLogPad.Core.Documents;
using MLogPad.Core.IO;
using MLogPad.Core.Search;

namespace MLogPad.Cli;

public static class CliApp
{
    public const int ExitOk = 0, ExitNoMatch = 1, ExitError = 2, ExitCancelled = 130;

    public static async Task<int> RunAsync(string[] args, CliConsole console, CancellationToken ct)
    {
        var root = BuildRoot(console);
        var config = new InvocationConfiguration
        {
            Output = console.Out,
            Error = console.Error,
            EnableDefaultExceptionHandler = false,
            // Ctrl+C is handled once, by the host (Program.cs), which cancels `ct`. System.CommandLine's own
            // handler would cancel a second time and, if the action outlives its timeout, return 130 by
            // itself (also for `tail -f`, whose normal end is Ctrl+C with exit 0).
            ProcessTerminationTimeout = null,
        };

        var parse = root.Parse(args);
        if (parse.Errors.Count > 0)
        {
            foreach (var e in parse.Errors) console.Error.WriteLine(e.Message);
            // Show usage on stderr so the user sees what is expected.
            await root.Parse(["--help"]).InvokeAsync(new InvocationConfiguration { Output = console.Error, Error = console.Error }, ct);
            return ExitError;
        }

        try
        {
            return await parse.InvokeAsync(config, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Report(console, ex, null);
        }
    }

    private static RootCommand BuildRoot(CliConsole console)
    {
        var common = new CommonOptions();
        var root = new RootCommand("mlogpad - read-only command-line access to large log files.");

        // Bare `mlogpad <file>` = view. Subcommand names win over a file named like a command.
        var file = new Argument<string?>("file")
        {
            Description = "Log file to view (same as `mlogpad view <file>`).",
            Arity = ArgumentArity.ZeroOrOne,
        };
        root.Arguments.Add(file);
        common.AddTo(root);
        root.SetAction(async (pr, ct) =>
        {
            var path = pr.GetValue(file);
            if (path is null)
            {
                console.Error.WriteLine("mlogpad: missing command or file");
                await root.Parse(["--help"]).InvokeAsync(new InvocationConfiguration { Output = console.Error, Error = console.Error }, ct);
                return ExitError;
            }
            return await Commands.LinesCommand.RunAsync(console, common, pr, path, [], ct).ConfigureAwait(false);
        });

        root.Subcommands.Add(Commands.LinesCommand.Build(console, common));
        root.Subcommands.Add(Commands.LinesCommand.BuildView(console, common));
        root.Subcommands.Add(Commands.HeadTailCommand.Build(console, common, tail: false));
        root.Subcommands.Add(Commands.HeadTailCommand.Build(console, common, tail: true));
        root.Subcommands.Add(Commands.SearchCommand.Build(console, common));
        // TODO(Task 8-9): replace the stubs below with the real commands.
        foreach (var name in new[] { "stats" })
            root.Subcommands.Add(BuildStub(console, name, common));
        return root;
    }

    // TODO(Tasks 5-8): stub, to be replaced by the real command.
    private static Command BuildStub(CliConsole console, string name, CommonOptions common)
    {
        var cmd = new Command(name, $"{name} (not implemented yet).");
        cmd.Arguments.Add(new Argument<string[]>("args") { Arity = ArgumentArity.ZeroOrMore });
        common.AddTo(cmd);
        cmd.SetAction(_ =>
        {
            console.Error.WriteLine($"mlogpad: {name}: not implemented yet");
            return ExitError;
        });
        return cmd;
    }

    /// <summary>The single place exceptions become `mlogpad: [file: ]message` on stderr plus an exit code.</summary>
    internal static int Report(CliConsole console, Exception ex, string? file)
    {
        if (ex is OperationCanceledException) return ExitCancelled;

        var message = ex switch
        {
            FileNotFoundException or DirectoryNotFoundException => "No such file or directory",
            UnauthorizedAccessException => "Permission denied",
            FileLockException l => $"File is locked by another process ({l.RequestedMode.ToString().ToLowerInvariant()})",
            _ => ex.Message,
        };
        // Option-level problems (encoding, pattern) are not about a particular file.
        var prefix = file is null || ex is UnsupportedEncodingException or InvalidSearchPatternException
            ? "mlogpad: " : $"mlogpad: {file}: ";
        console.Error.WriteLine(prefix + message);
        if (ex is not (FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or FileLockException
            or UnsupportedEncodingException or InvalidSearchPatternException)
            && Environment.GetEnvironmentVariable("MLOGPAD_DEBUG") == "1")
            console.Error.WriteLine(ex.ToString());
        return ExitError;
    }
}
