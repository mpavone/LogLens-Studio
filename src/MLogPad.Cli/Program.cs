using System.Text;
using MLogPad.Cli;

// Our own writer emits UTF-8 bytes; a Windows console window must render them as UTF-8. The code page
// belongs to the console (shared with the parent shell), so it is restored at exit and left alone
// when output is redirected. Without a console the setter can throw: then there is nothing to render.
Encoding? previousOutputEncoding = null;
if (OperatingSystem.IsWindows() && !Console.IsOutputRedirected)
{
    try
    {
        previousOutputEncoding = Console.OutputEncoding;
        Console.OutputEncoding = new UTF8Encoding(false);
    }
    catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or ArgumentException)
    {
        previousOutputEncoding = null;
    }
}

var stdout = StandardStreams.CreateStdout(Console.IsOutputRedirected);
var console = new CliConsole(stdout, Console.Error, StandardStreams.CreateStdin(),
    Console.IsOutputRedirected, Console.IsInputRedirected);

using var cts = new CancellationTokenSource();
var interrupt = new InterruptHandler(cts);
ConsoleCancelEventHandler onCancel = (_, e) => e.Cancel = interrupt.OnInterrupt();
Console.CancelKeyPress += onCancel;

int exit;
bool writeFailed = false;
try
{
    exit = await CliApp.RunAsync(args, console, cts.Token);
}
finally
{
    Console.CancelKeyPress -= onCancel; // before cts is disposed
    try { stdout.Flush(); stdout.Dispose(); }
    catch (IOException e) when (MLogPad.Cli.Output.LineWriter.IsBrokenPipe(e)) { /* reader gone: stop quietly */ }
    catch (IOException e) when (console.LineOut.WriteError is null)
    {
        // Output written outside the line writer (help, usage) could not be written either.
        Console.Error.WriteLine($"mlogpad: write error: {e.Message}");
        writeFailed = true;
    }
    catch (IOException) { /* already reported */ }
    if (previousOutputEncoding is not null)
    {
        try { Console.OutputEncoding = previousOutputEncoding; }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or ArgumentException) { }
    }
}
return writeFailed ? CliApp.ExitError : exit;
