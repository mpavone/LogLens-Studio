namespace MLogPad.Cli;

/// <summary>The process streams a command runs against; tests substitute in-memory ones.</summary>
public sealed record CliConsole(TextWriter Out, TextWriter Error, TextReader In,
    bool IsOutputRedirected, bool IsInputRedirected);
