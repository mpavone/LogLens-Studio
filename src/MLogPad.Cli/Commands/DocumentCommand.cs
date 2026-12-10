using System.CommandLine;
using MLogPad.Cli.Output;
using MLogPad.Core.Documents;

namespace MLogPad.Cli.Commands;

/// <summary>Shared scaffolding for commands that open a file and print lines: options, document and
/// writer lifetime, and the central exception mapping.</summary>
internal static class DocumentCommand
{
    public static async Task<int> RunAsync(CliConsole console, CommonOptions common, ParseResult pr, string path,
        bool monitorChanges, Func<LogDocument, LineWriter, CancellationToken, Task> body, CancellationToken ct,
        TimeSpan? pollInterval = null)
    {
        try
        {
            var options = common.ToDocumentOptions(pr, monitorChanges);
            if (pollInterval is { } interval) options = options with { PollInterval = interval };
            using var doc = LogDocument.Open(path, options);
            var writer = console.LineOut;
            try
            {
                await body(doc, writer, ct).ConfigureAwait(false);
            }
            finally
            {
                await writer.FlushAsync().ConfigureAwait(false);
            }
            return CliApp.ExitOk;
        }
        catch (Exception ex)
        {
            return CliApp.Report(console, ex, path);
        }
    }
}
