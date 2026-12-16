using LogLens.Cli.Output;

namespace LogLens.Cli;

/// <summary>The process streams a command runs against; tests substitute in-memory ones.</summary>
public sealed record CliConsole(TextWriter Out, TextWriter Error, TextReader In,
    bool IsOutputRedirected, bool IsInputRedirected)
{
    /// <summary>The one line writer over <see cref="Out"/>: once it saw the reader go away
    /// (<see cref="LineWriter.IsStopped"/>), every command and every further input stops.</summary>
    internal LineWriter LineOut { get; } = new(Out);

    /// <summary>A terminal on both standard input and output, and the viewer not turned off with
    /// <c>LOGLENS_NO_TUI=1</c>: `view` opens the terminal viewer instead of printing the file.</summary>
    public bool IsInteractive => !IsOutputRedirected && !IsInputRedirected
        && Environment.GetEnvironmentVariable("LOGLENS_NO_TUI") != "1";
}
