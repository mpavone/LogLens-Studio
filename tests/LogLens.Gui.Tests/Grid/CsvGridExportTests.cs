using System.Text;
using Avalonia.Threading;
using LogLens.Core.Csv;
using LogLens.Gui.Grid;
using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Tests.Grid;

/// <summary>Export of CSV grid rows (Task 10): the raw record text of the selected or filtered rows.</summary>
public sealed class CsvGridExportTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-grid-export-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Target => Path.Combine(_dir, "picked.csv");

    private sealed record Setup(MainWindowViewModel Main, DocumentViewModel Tab, CsvGridViewModel Grid, FakeDialogs Dialogs, FakePrompt Prompt);

    private async Task<Setup> OpenGridAsync(string content, string name = "data.csv")
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        var dialogs = new FakeDialogs { ExportTarget = Target };
        var prompt = new FakePrompt(true);
        var main = new MainWindowViewModel { Settings = new AppSettings(), Dialogs = dialogs, Prompt = prompt };
        var tab = await main.OpenFileAsync(path, ct: Ct);
        Assert.NotNull(tab);
        await tab.FormatReady;
        await tab.Document.WaitForIndexAsync(Ct);
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        var grid = tab.Grid!;
        await grid.Index.WaitForCompleteAsync(Ct);
        await Poll.UntilAsync(() => !grid.Dialect.HasHeader || grid.HeaderNames is not null, "the header names");
        Dispatcher.UIThread.RunJobs();
        return new Setup(main, tab, grid, dialogs, prompt);
    }

    [Fact]
    public void Export_SelectedRows_WithHeader() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenGridAsync("id,name\r\n1,a\r\n2,b\r\n3,c\r\n4,d\r\n");
        try
        {
            Assert.True(s.Main.ExportCommand.CanExecute(null));   // one cell selected: its row
            s.Grid.ReportSelection(new GridPosition(1, 0), new GridPosition(2, 1));   // data rows 2 and 3
            Assert.True(s.Main.ExportCommand.CanExecute(null));

            await s.Main.ExportCommand.ExecuteAsync(null);

            Assert.Equal([("data-export.csv", (string?)_dir)], s.Dialogs.ExportQuestions);
            Assert.Equal("id,name\r\n2,b\r\n3,c\r\n", File.ReadAllText(Target));
            Assert.False(new UTF8Encoding().GetPreamble().SequenceEqual(File.ReadAllBytes(Target).Take(3)));
            Assert.Equal($"Exported 2 rows to {Target}", s.Main.StatusMessage);
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void Export_Filtered_AllMatching() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenGridAsync("id,name\n1,x\n2,y\n3,x\n4,y\n5,x\n");
        try
        {
            s.Tab.Search.Pattern = "x";
            await s.Tab.RunFindAllCommand.ExecuteAsync(null);
            s.Tab.FilterEnabled = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, s.Grid.Rows.RowCount);
            Assert.True(s.Main.ExportCommand.CanExecute(null));   // the filter, no multi-cell selection

            await s.Main.ExportCommand.ExecuteAsync(null);

            Assert.Equal("id,name\n1,x\n3,x\n5,x\n", File.ReadAllText(Target));
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void Export_KeepsQuotedMultiLineRecords() => HeadlessApp.RunAsync(async () =>
    {
        string text = "id,note\n1,\"line one\nline two\"\n2,\"say \"\"hi\"\"\"\n3,plain";   // no final break
        var s = await OpenGridAsync(text);
        try
        {
            s.Grid.ReportSelection(new GridPosition(0, 0), new GridPosition(2, 1));

            await s.Main.ExportCommand.ExecuteAsync(null);

            Assert.Equal(text, File.ReadAllText(Target));
            // The last record without a break gets one when another record follows it.
            var rows = s.Grid.Rows;
            await ExportService.ExportRecordsAsync(s.Tab.Document, s.Grid.Index, rows, rows.Version, 2, 2, false,
                Path.Combine(_dir, "last.csv"), null, Ct);
            Assert.Equal("3,plain", File.ReadAllText(Path.Combine(_dir, "last.csv")));
            await ExportService.ExportRecordsAsync(s.Tab.Document, s.Grid.Index, rows, rows.Version, 1, 2, true,
                Path.Combine(_dir, "two.csv"), null, Ct);
            Assert.Equal("id,note\n2,\"say \"\"hi\"\"\"\n3,plain", File.ReadAllText(Path.Combine(_dir, "two.csv")));
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void Export_Utf16Source_WritesUtf8() => HeadlessApp.RunAsync(async () =>
    {
        string path = Path.Combine(_dir, "u16.csv");
        File.WriteAllText(path, "a;b\r\nè;€\r\nx;y\r\n", new UnicodeEncoding(false, true));
        var main = new MainWindowViewModel { Settings = new AppSettings() };
        var tab = await main.OpenFileAsync(path, ct: Ct);
        Assert.NotNull(tab);
        await tab.FormatReady;
        await tab.Document.WaitForIndexAsync(Ct);
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        var grid = tab.Grid!;
        await grid.Index.WaitForCompleteAsync(Ct);
        try
        {
            await ExportService.ExportRecordsAsync(tab.Document, grid.Index, grid.Rows, grid.Rows.Version, 0, 1, grid.Dialect.HasHeader,
                Target, null, Ct);
            Assert.Equal(grid.Dialect.HasHeader ? "a;b\r\nè;€\r\nx;y\r\n" : "a;b\r\nè;€\r\n", File.ReadAllText(Target));
            Assert.DoesNotContain((byte)0, File.ReadAllBytes(Target));
        }
        finally
        {
            await main.CloseAllAsync();
        }
    });

    [Fact]
    public void Export_StaleVersion_FailsAndWritesNothing() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenGridAsync("id,name\n1,a\n2,b\n");
        try
        {
            var ex = await Assert.ThrowsAsync<ExportException>(() => ExportService.ExportRecordsAsync(s.Tab.Document,
                s.Grid.Index, s.Grid.Rows, s.Grid.Rows.Version + 2, 0, 1, true, Target, null, Ct));
            Assert.Equal(ExportService.ChangedMessage, ex.Message);
            Assert.False(File.Exists(Target));
            Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void CopyTooLarge_OffersExport() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenGridAsync("id,name\n1,a\n2,b\n3,c\n");
        try
        {
            s.Grid.ReportSelection(new GridPosition(0, 0), new GridPosition(1, 1));

            await s.Main.OfferExportSelectionAsync(s.Tab);

            Assert.Equal([("Copy", "Selection too large to copy — export the selected rows to a file instead?")], s.Prompt.Confirms);
            Assert.Equal("id,name\n1,a\n2,b\n", File.ReadAllText(Target));
            Assert.Null(s.Tab.Notification);

            s.Prompt.Answer = false;
            await s.Main.OfferExportSelectionAsync(s.Tab);
            Assert.Equal(DocumentViewModel.CopyTooLargeNotice, s.Tab.Notification);
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void Export_SingleCell_ExportsItsRow_SingularWording() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenGridAsync("id,name\n1,a\n2,b\n");
        try
        {
            s.Grid.ReportSelection(new GridPosition(1, 1), new GridPosition(1, 1));

            await s.Main.ExportCommand.ExecuteAsync(null);

            Assert.Equal("id,name\n2,b\n", File.ReadAllText(Target));
            Assert.Equal($"Exported 1 row to {Target}", s.Main.StatusMessage);
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void Export_NoHeaderDialect_WritesNoSeparateHeader() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenGridAsync("id,name\n1,a\n2,b\n");
        try
        {
            await s.Grid.ChangeDialectAsync(s.Grid.Dialect with { HasHeader = false });
            await s.Grid.Index.WaitForCompleteAsync(Ct);
            Assert.False(s.Grid.Dialect.HasHeader);
            s.Grid.ReportSelection(new GridPosition(1, 0), new GridPosition(1, 0));

            await s.Main.ExportCommand.ExecuteAsync(null);

            Assert.Equal("1,a\n", File.ReadAllText(Target));   // row 1 only, the header record is a data row here
            Assert.Equal($"Exported 1 row to {Target}", s.Main.StatusMessage);
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void Export_LargeUtf16_EmojiAcrossChunkBoundary_RawBytes() => HeadlessApp.RunAsync(async () =>
    {
        // The record's 64 KB read ends between the two UTF-16 code units of the emoji (char 32,767 = byte 65,534).
        string text = "a\r\n" + new string('x', 32_767) + "\U0001F600\r\nb\r\n";
        string path = Path.Combine(_dir, "big16.csv");
        File.WriteAllText(path, text, new UnicodeEncoding(false, true));
        var main = new MainWindowViewModel { Settings = new AppSettings() };
        var tab = await main.OpenFileAsync(path, ct: Ct);
        Assert.NotNull(tab);
        await tab.FormatReady;
        await tab.Document.WaitForIndexAsync(Ct);
        var grid = new CsvGridViewModel(tab.Document, new CsvDialect(',', '"', false));
        try
        {
            await grid.Index.WaitForCompleteAsync(Ct);
            long n = await ExportService.ExportRecordsAsync(tab.Document, grid.Index, grid.Rows, grid.Rows.Version, 0,
                grid.Rows.RowCount - 1, false, Target, null, Ct);

            Assert.Equal(3, n);   // no header: every record is a data row
            Assert.Equal(new UTF8Encoding(false).GetBytes(text), File.ReadAllBytes(Target));   // no BOM, no U+FFFD
        }
        finally
        {
            grid.Dispose();
            await main.CloseAllAsync();
        }
    });

    [Fact]
    public void Export_ToTheSourceFile_IsRefused() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenGridAsync("id,name\n1,a\n2,b\n");
        try
        {
            string source = Path.Combine(_dir, "data.csv");
            string before = File.ReadAllText(source);
            var ex = await Assert.ThrowsAsync<ExportException>(() => ExportService.ExportRecordsAsync(s.Tab.Document,
                s.Grid.Index, s.Grid.Rows, s.Grid.Rows.Version, 0, 1, true, source, null, Ct));
            Assert.Equal(ExportService.SameFileMessage, ex.Message);
            Assert.Equal(before, File.ReadAllText(source));
            Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    private sealed class HookStream(Stream inner, Action onWrite) : Stream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            onWrite();
            inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            onWrite();
            inner.Write(buffer);
        }

        public override void Flush() => inner.Flush();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    [Fact]
    public void Export_CancelledOrFailed_LeavesNoTempAndTheTargetUntouched() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenGridAsync(Csv(2_000));
        try
        {
            File.WriteAllText(Target, "previous");
            var rows = s.Grid.Rows;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExportService.ExportRecordsAsync(s.Tab.Document,
                s.Grid.Index, rows, rows.Version, 0, rows.RowCount - 1, true, Target, null, cts.Token,
                st => new HookStream(st, cts.Cancel)));
            Assert.Equal("previous", File.ReadAllText(Target));
            Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));

            await Assert.ThrowsAsync<IOException>(() => ExportService.ExportRecordsAsync(s.Tab.Document, s.Grid.Index,
                rows, rows.Version, 0, rows.RowCount - 1, true, Target, null, Ct,
                st => new HookStream(st, () => throw new IOException("disk full"))));
            Assert.Equal("previous", File.ReadAllText(Target));
            Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    private static string Csv(int rows) => "id,name\n" + string.Concat(Enumerable.Range(0, rows).Select(i => $"{i},n{i}\n"));

    [Fact]
    public void Export_CrLfFile_KeepsCrLf() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenGridAsync("id,name\r\n1,a\r\n2,b");   // the last record has no break
        try
        {
            var rows = s.Grid.Rows;
            await ExportService.ExportRecordsAsync(s.Tab.Document, s.Grid.Index, rows, rows.Version, 0, 1, true, Target,
                null, Ct);
            Assert.Equal("id,name\r\n1,a\r\n2,b", File.ReadAllText(Target));
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });
}
