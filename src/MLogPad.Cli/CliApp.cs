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
        var root = new RootCommand("mlogpad - read-only command-line access to large log files.");
        root.Subcommands.Add(BuildLines(console));
        // TODO(Task 4-8): replace the stubs below with the real commands.
        foreach (var name in new[] { "head", "tail", "search", "stats" })
            root.Subcommands.Add(BuildStub(console, name));
        return root;
    }

    // TODO(Task 4): `lines` prints the requested ranges; for now it only opens the file.
    private static Command BuildLines(CliConsole console)
    {
        var file = new Argument<string>("file") { Description = "The log file." };
        var ranges = new Argument<string[]>("ranges") { Description = "Line numbers or ranges (1-based).", Arity = ArgumentArity.ZeroOrMore };
        var cmd = new Command("lines", "Print selected lines of a file.");
        cmd.Arguments.Add(file);
        cmd.Arguments.Add(ranges);
        CommonOptions.AddTo(cmd);
        cmd.SetAction(pr =>
        {
            var path = pr.GetValue(file)!;
            try
            {
                var options = CommonOptions.ToDocumentOptions(pr, monitorChanges: false);
                using var doc = LogDocument.Open(path, options);
                return ExitOk;
            }
            catch (Exception ex)
            {
                return Report(console, ex, path);
            }
        });
        return cmd;
    }

    // TODO(Tasks 5-8): stub, to be replaced by the real command.
    private static Command BuildStub(CliConsole console, string name)
    {
        var cmd = new Command(name, $"{name} (not implemented yet).");
        cmd.Arguments.Add(new Argument<string[]>("args") { Arity = ArgumentArity.ZeroOrMore });
        CommonOptions.AddTo(cmd);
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
