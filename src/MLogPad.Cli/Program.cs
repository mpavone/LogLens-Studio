using System.Text;
using MLogPad.Cli;

Console.OutputEncoding = new UTF8Encoding(false);
var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false), 1 << 16) { AutoFlush = false };
var console = new CliConsole(stdout, Console.Error, Console.In, Console.IsOutputRedirected, Console.IsInputRedirected);

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

int exit;
try
{
    exit = await CliApp.RunAsync(args, console, cts.Token);
}
finally
{
    try { stdout.Flush(); stdout.Dispose(); } catch (IOException) { /* broken pipe: stop quietly */ }
}
return exit;
