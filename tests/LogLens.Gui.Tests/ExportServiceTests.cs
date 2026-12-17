using LogLens.Core.Viewing;
using System.Text;
using LogLens.Core.Documents;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Tests;

/// <summary>Export of rows / a selection to a new file: exact text, full truncated lines, UTF-8 output, temp file
/// moved over the target, cancellation and failures leave no temp and the target untouched.</summary>
public sealed class ExportServiceTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("loglens-export-");

    public void Dispose() => _dir.Delete(recursive: true);

    private string Target => Path.Combine(_dir.FullName, "out.log");

    private static async Task<LogDocument> OpenAsync(string path)
    {
        var doc = LogDocument.Open(path, new LogDocumentOptions { MonitorChanges = false });
        await doc.WaitForIndexAsync(Ct);
        return doc;
    }

    private string[] FilesInDir() => _dir.GetFiles().Select(f => f.Name).Order().ToArray();

    [Fact]
    public async Task Rows2To4_WriteTheirExactText_WithLfEndings()
    {
        using var log = new TempLog("one\r\ntwo\r\nthree\r\nfour\r\nfive\r\n");
        using var doc = await OpenAsync(log.Path);
        using var rows = new DocumentRowSource(doc);

        long written = await ExportService.ExportAsync(doc, rows, 1, 3, Target, null, Ct);

        Assert.Equal(3, written);
        Assert.Equal(Encoding.UTF8.GetBytes("two\nthree\nfour\n"), File.ReadAllBytes(Target));
        Assert.Equal(["out.log"], FilesInDir());
    }

    [Fact]
    public async Task FilteredRows_WriteOnlyTheirLines()
    {
        var text = new StringBuilder();
        for (int i = 1; i <= 100; i++) text.Append("line ").Append(i).Append('\n');
        using var log = new TempLog(text.ToString());
        using var doc = await OpenAsync(log.Path);
        var rows = new FilteredRowSource(Enumerable.Range(1, 10).Select(i => (long)(i * 10 - 1)).ToList());

        long written = await ExportService.ExportAsync(doc, rows, 0, rows.RowCount - 1, Target, null, Ct);

        Assert.Equal(10, written);
        string expected = string.Concat(Enumerable.Range(1, 10).Select(i => $"line {i * 10}\n"));
        Assert.Equal(expected, File.ReadAllText(Target));
    }

    [Fact]
    public async Task PartialSelection_TrimsTheFirstAndLastLine()
    {
        using var log = new TempLog("alpha\nbravo\ncharlie\ndelta\necho\n");
        using var doc = await OpenAsync(log.Path);
        using var rows = new DocumentRowSource(doc);

        long written = await ExportService.ExportAsync(doc, rows, rows.Version, new TextPosition(1, 2),
            new TextPosition(3, 3), Target, null, Ct);

        Assert.Equal(3, written);
        Assert.Equal("avo\ncharlie\ndel\n", File.ReadAllText(Target));   // a non-empty file always ends with \n
    }

    [Fact]
    public async Task SelectionToTheStartOfTheNextRow_EndsWithTheLineBreak()
    {
        using var log = new TempLog("alpha\nbravo\ncharlie\n");
        using var doc = await OpenAsync(log.Path);
        using var rows = new DocumentRowSource(doc);

        long written = await ExportService.ExportAsync(doc, rows, rows.Version, new TextPosition(0, 0),
            new TextPosition(2, 0), Target, null, Ct);

        Assert.Equal(2, written);
        Assert.Equal("alpha\nbravo\n", File.ReadAllText(Target));
    }

    [Fact]
    public async Task ExportFile_AlwaysEndsWithALineEnding()
    {
        using var log = new TempLog("alpha\nbravo\n");
        using var doc = await OpenAsync(log.Path);
        using var rows = new DocumentRowSource(doc);

        await ExportService.ExportAsync(doc, rows, rows.Version, new TextPosition(0, 0), new TextPosition(1, 5),
            Target, null, Ct);
        Assert.Equal("alpha\nbravo\n", File.ReadAllText(Target));

        await ExportService.ExportAsync(doc, rows, rows.Version, new TextPosition(1, 1), new TextPosition(1, 3),
            Target, null, Ct);
        Assert.Equal("ra\n", File.ReadAllText(Target));

        await ExportService.ExportAsync(doc, rows, rows.Version, new TextPosition(0, 0),
            new TextPosition(1, TextPosition.LineEnd), Target, null, Ct);
        Assert.Equal("alpha\nbravo\n", File.ReadAllText(Target));
    }

    [Fact]
    public async Task ReversedSelection_IsOrdered()
    {
        using var log = new TempLog("alpha\nbravo\n");
        using var doc = await OpenAsync(log.Path);
        using var rows = new DocumentRowSource(doc);

        await ExportService.ExportAsync(doc, rows, rows.Version, new TextPosition(1, 2), new TextPosition(0, 3),
            Target, null, Ct);

        Assert.Equal("ha\nbr\n", File.ReadAllText(Target));
    }

    [Fact]
    public async Task TruncatedLines_AreWrittenInFull()
    {
        // Lines of 100,000 'x' + LF: shown truncated at 65,536 bytes, exported whole.
        var doc = new ScriptedDocument(3, 100_001);
        var rows = new SteppedRows(3);

        long written = await ExportService.ExportAsync(doc, rows, 0, 2, Target, null, Ct);

        Assert.Equal(3, written);
        string line = new('x', 100_000);
        Assert.Equal(line + "\n" + line + "\n" + line + "\n", File.ReadAllText(Target));
    }

    [Fact]
    public async Task PartialSelectionOfATruncatedLine_ToItsDisplayedEnd_TakesTheRestOfTheFullLine()
    {
        var doc = new ScriptedDocument(2, 100_001);
        var rows = new SteppedRows(2);

        // From char 10 of row 0 to the end of the displayed part of row 1 (= the end of the full line).
        await ExportService.ExportAsync(doc, rows, 0, new TextPosition(0, 10),
            new TextPosition(1, VisibleLineCache.MaxDisplayBytes), Target, null, Ct);

        Assert.Equal(new string('x', 99_990) + "\n" + new string('x', 100_000) + "\n", File.ReadAllText(Target));
    }

    [Fact]
    public async Task Utf16Source_IsWrittenAsUtf8WithoutBom()
    {
        using var log = new TempLog("");
        File.WriteAllBytes(log.Path, [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("héllo\r\nwörld ✓\r\n")]);
        using var doc = await OpenAsync(log.Path);
        using var rows = new DocumentRowSource(doc);

        await ExportService.ExportAsync(doc, rows, 0, 1, Target, null, Ct);

        Assert.Equal(new UTF8Encoding(false).GetBytes("héllo\nwörld ✓\n"), File.ReadAllBytes(Target));
    }

    [Fact]
    public async Task ExistingTarget_IsReplaced()
    {
        File.WriteAllText(Target, "old content that is longer than the new one");
        using var log = new TempLog("new\n");
        using var doc = await OpenAsync(log.Path);
        using var rows = new DocumentRowSource(doc);

        await ExportService.ExportAsync(doc, rows, 0, 0, Target, null, Ct);

        Assert.Equal("new\n", File.ReadAllText(Target));
        Assert.Equal(["out.log"], FilesInDir());
    }

    [Fact]
    public async Task CancelMidExport_LeavesNoTargetAndNoTemp()
    {
        var doc = new ScriptedDocument(5_000_000, 101);   // ~500 MB of lines
        using var cts = new CancellationTokenSource();
        doc.OnRead = n => { if (n == 10_000) cts.Cancel(); };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ExportService.ExportAsync(doc, new SteppedRows(5_000_000), 0, 4_999_999, Target, null, cts.Token));

        Assert.Empty(FilesInDir());
        Assert.True(doc.Reads < 100_000, $"{doc.Reads} reads after the cancel");
    }

    [Fact]
    public async Task CancelMidExport_LeavesAnExistingTargetUntouched()
    {
        File.WriteAllText(Target, "keep me");
        var doc = new ScriptedDocument(1_000_000, 11);
        using var cts = new CancellationTokenSource();
        doc.OnRead = n => { if (n == 1_000) cts.Cancel(); };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ExportService.ExportAsync(doc, new SteppedRows(1_000_000), 0, 999_999, Target, null, cts.Token));

        Assert.Equal("keep me", File.ReadAllText(Target));
        Assert.Equal(["out.log"], FilesInDir());
    }

    [Fact]
    public async Task ReadErrorMidExport_DeletesTheTemp_AndLeavesTheTargetUntouched()
    {
        File.WriteAllText(Target, "keep me");
        var doc = new ScriptedDocument(10_000, 11);
        doc.OnRead = n => { if (n == 500) throw new IOException("disk gone"); };

        var ex = await Assert.ThrowsAsync<IOException>(() =>
            ExportService.ExportAsync(doc, new SteppedRows(10_000), 0, 9_999, Target, null, Ct));

        Assert.Equal("disk gone", ex.Message);
        Assert.Equal("keep me", File.ReadAllText(Target));
        Assert.Equal(["out.log"], FilesInDir());
    }

    [Fact]
    public async Task WriteErrorMidExport_DeletesTheTemp_AndLeavesTheTargetUntouched()
    {
        File.WriteAllText(Target, "keep me");
        var doc = new ScriptedDocument(100_000, 11);   // ~1.1 MB of text, the disk is "full" after 200 KB

        var ex = await Assert.ThrowsAsync<IOException>(() => ExportService.ExportAsync(doc, new SteppedRows(100_000), 0,
            new TextPosition(0, 0), new TextPosition(99_999, TextPosition.LineEnd), Target, null, Ct,
            wrapStream: s => new FullDiskStream(s, 200_000)));

        Assert.Equal(FullDiskStream.Message, ex.Message);
        Assert.Equal("keep me", File.ReadAllText(Target));
        Assert.Equal(["out.log"], FilesInDir());
    }

    [Fact]
    public async Task RowsRenumberedMidExport_AbortWithAMessage_AndNoTemp()
    {
        var doc = new ScriptedDocument(10_000, 11);
        var rows = new SteppedRows(10_000);
        doc.OnRead = n => { if (n == 500) Interlocked.Increment(ref rows.VersionValue); };

        var ex = await Assert.ThrowsAsync<ExportException>(() =>
            ExportService.ExportAsync(doc, rows, 0, 9_999, Target, null, Ct));

        Assert.Contains("changed", ex.Message);
        Assert.Empty(FilesInDir());
    }

    [Fact]
    public async Task RowsAlreadyRenumbered_BeforeTheStart_AbortWithoutWriting()
    {
        var doc = new ScriptedDocument(10, 11);
        var rows = new SteppedRows(10) { VersionValue = 5 };

        await Assert.ThrowsAsync<ExportException>(() => ExportService.ExportAsync(doc, rows, version: 4,
            new TextPosition(0, 0), new TextPosition(9, TextPosition.LineEnd), Target, null, Ct));

        Assert.Empty(FilesInDir());
    }

    [Fact]
    public async Task TargetEqualToTheOpenDocument_IsRefused_AndTheDocumentIsUntouched()
    {
        string source = Path.Combine(_dir.FullName, "app.log");
        File.WriteAllText(source, "one\ntwo\n");
        using var doc = await OpenAsync(source);
        using var rows = new DocumentRowSource(doc);
        // Not the same string: compared as normalized full paths.
        string same = Path.Combine(_dir.FullName, ".", "sub", "..", "app.log");

        var ex = await Assert.ThrowsAsync<ExportException>(() => ExportService.ExportAsync(doc, rows, 0, 1, same, null, Ct));

        Assert.Contains("open document", ex.Message);
        Assert.Equal("one\ntwo\n", File.ReadAllText(source));
        Assert.Equal(["app.log"], FilesInDir());
    }

    [Fact]
    public async Task Progress_IsReported_BetweenZeroAndOne()
    {
        var doc = new ScriptedDocument(20_000, 11);
        var reports = new List<double>();
        var progress = new SyncProgress(reports.Add);

        await ExportService.ExportAsync(doc, new SteppedRows(20_000), 0, new TextPosition(0, 0),
            new TextPosition(19_999, TextPosition.LineEnd), Target, progress, Ct, progressInterval: TimeSpan.Zero);

        Assert.NotEmpty(reports);
        Assert.All(reports, p => Assert.InRange(p, 0, 1));
        Assert.Equal(reports.Order(), reports);
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
