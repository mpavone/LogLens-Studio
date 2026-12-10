using MLogPad.Cli.Output;

namespace MLogPad.Cli;

/// <summary>The process streams a command runs against; tests substitute in-memory ones.</summary>
public sealed record CliConsole(TextWriter Out, TextWriter Error, TextReader In,
    bool IsOutputRedirected, bool IsInputRedirected)
{
    /// <summary>The one line writer over <see cref="Out"/>: once it saw the reader go away
    /// (<see cref="LineWriter.PipeClosed"/>), every command and every further input stops.</summary>
    internal LineWriter LineOut { get; } = new(Out);
}
