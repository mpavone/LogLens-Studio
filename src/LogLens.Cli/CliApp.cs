using System.CommandLine;
using LogLens.Core.Documents;
using LogLens.Core.IO;
using LogLens.Core.Search;

namespace LogLens.Cli;

public static class CliApp
{
    public const int ExitOk = 0, ExitNoMatch = 1, ExitError = 2, ExitInvalidInput = 3, ExitCancelled = 130;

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

        var parse = root.Parse(BareFileAsView(args, root));
        if (parse.Errors.Count > 0)
        {
            foreach (var e in parse.Errors) console.Error.WriteLine(e.Message);
            var command = parse.CommandResult.Command;
            console.Error.WriteLine(command is RootCommand
                ? "Run 'loglens --help' for usage."
                : $"Run 'loglens {command.Name} --help' for usage.");
            return ExitError;
        }

        int exit;
        try
        {
            exit = await parse.InvokeAsync(config, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            exit = Report(console, ex, null);
        }
        return ReportWriteError(console) ?? exit;
    }

    /// <summary>Output that could not be written (other than to a closed pipe) is an error: exit 2.</summary>
    internal static int? ReportWriteError(CliConsole console)
    {
        if (console.LineOut.WriteError is not { } e) return null;
        console.Error.WriteLine($"loglens: write error: {e.Message}");
        return ExitError;
    }

    /// <summary>
    /// Bare `loglens [options] &lt;file&gt;` means `loglens view [options] &lt;file&gt;`: when no argument names a
    /// command (subcommand names win over a file named like a command) and help or version is not asked
    /// for. Rewriting before parsing keeps the root free of a file argument, which System.CommandLine
    /// would otherwise show in the usage of every subcommand.
    /// </summary>
    internal static string[] BareFileAsView(string[] args, RootCommand root)
    {
        if (args.Length == 0) return args;
        foreach (var a in args)
        {
            if (a is "-h" or "-?" or "--help" or "/?" or "/h" or "--version") return args;
            if (root.Subcommands.Any(c => c.Name == a)) return args;
        }
        return ["view", .. args];
    }

    private static RootCommand BuildRoot(CliConsole console)
    {
        var common = new CommonOptions();
        var root = new RootCommand(
            "loglens - read-only command-line access to large log files.\n" +
            "loglens <file> is the same as loglens view <file>.");
        common.AddTo(root); // `loglens --lock detached lines f 1`: global options may precede the command
        root.SetAction(async (pr, ct) =>
        {
            console.Error.WriteLine("loglens: missing command or file");
            await root.Parse(["--help"]).InvokeAsync(new InvocationConfiguration { Output = console.Error, Error = console.Error }, ct);
            return ExitError;
        });

        root.Subcommands.Add(Commands.LinesCommand.Build(console, common));
        root.Subcommands.Add(Commands.LinesCommand.BuildView(console, common));
        root.Subcommands.Add(Commands.HeadTailCommand.Build(console, common, tail: false));
        root.Subcommands.Add(Commands.HeadTailCommand.Build(console, common, tail: true));
        root.Subcommands.Add(Commands.SearchCommand.Build(console, common));
        root.Subcommands.Add(Commands.StatsCommand.Build(console, common));
        root.Subcommands.Add(Commands.FormatCommand.Build(console, common));
        return root;
    }

    /// <summary>The single place exceptions become `loglens: [file: ]message` on stderr plus an exit code.</summary>
    internal static int Report(CliConsole console, Exception ex, string? file)
    {
        if (ex is OperationCanceledException) return ExitCancelled;

        // Option-level problems (encoding, pattern) are not about a particular file.
        var prefix = file is null || ex is UnsupportedEncodingException or InvalidSearchPatternException
            ? "loglens: " : $"loglens: {file}: ";
        console.Error.WriteLine(prefix + Describe(ex));
        if (!IsExpected(ex) && Environment.GetEnvironmentVariable("LOGLENS_DEBUG") == "1")
            console.Error.WriteLine(ex.ToString());
        return ExitError;
    }

    /// <summary>The user-facing message for an exception (without the `loglens: file: ` prefix).</summary>
    internal static string Describe(Exception ex) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException => "No such file or directory",
        PathIsDirectoryException => "Is a directory",
        UnauthorizedAccessException => "Permission denied",
        FileLockException l => $"File is locked by another process ({l.RequestedMode.ToString().ToLowerInvariant()})",
        _ => ex.Message,
    };

    /// <summary>Conditions a user causes (no stack trace even with LOGLENS_DEBUG=1).</summary>
    private static bool IsExpected(Exception ex) => ex is FileNotFoundException or DirectoryNotFoundException
        or PathIsDirectoryException or UnauthorizedAccessException or FileLockException
        or UnsupportedEncodingException or InvalidSearchPatternException;
}
