using System.Text;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests;

/// <summary>File › Export… and the export offered when a copy is too large: what is exported, the save picker, the
/// status bar progress, cancellation and the messages.</summary>
public sealed class ExportCommandTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("loglens-export-cmd-");

    public void Dispose() => _dir.Delete(recursive: true);

    private string Target => Path.Combine(_dir.FullName, "picked.log");

    private string WriteLog(string text)
    {
        string path = Path.Combine(_dir.FullName, "app.log");
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(text));
        return path;
    }

    private sealed record Setup(MainWindowViewModel Main, DocumentViewModel Tab, FakeDialogs Dialogs, FakePrompt Prompt);

    private static async Task<Setup> OpenAsync(string path, bool confirm = true)
    {
        var dialogs = new FakeDialogs();
        var prompt = new FakePrompt(confirm);
        var main = new MainWindowViewModel { Dialogs = dialogs, Prompt = prompt };
        var tab = await main.OpenFileAsync(path);
        Assert.NotNull(tab);
        await tab.Document.WaitForIndexAsync(Ct);
        return new Setup(main, tab, dialogs, prompt);
    }

    [Fact]
    public void Export_IsEnabledOnlyWithSomethingToExport() => HeadlessApp.RunAsync(async () =>
    {
        var text = new StringBuilder();
        for (int i = 1; i <= 50; i++) text.Append("line ").Append(i).Append(i % 10 == 0 ? " match\n" : "\n");
        var s = await OpenAsync(WriteLog(text.ToString()));
        try
        {
            var changes = 0;
            s.Main.ExportCommand.CanExecuteChanged += (_, _) => changes++;
            Assert.False(s.Main.ExportCommand.CanExecute(null));   // empty selection, no filter

            s.Tab.ReportSelection(new TextPosition(0, 0), new TextPosition(0, 3));
            Assert.True(s.Main.ExportCommand.CanExecute(null));
            Assert.True(changes > 0);
            s.Tab.ReportSelection(new TextPosition(0, 3), new TextPosition(0, 3));
            Assert.False(s.Main.ExportCommand.CanExecute(null));

            s.Tab.Search.Pattern = "match";
            await s.Tab.RunFindAllCommand.ExecuteAsync(null);
            s.Tab.FilterEnabled = true;
            s.Tab.ReportSelection(new TextPosition(1, 0), new TextPosition(1, 0));
            Assert.True(s.Main.ExportCommand.CanExecute(null));   // the filtered rows
            s.Tab.FilterEnabled = false;
            Assert.False(s.Main.ExportCommand.CanExecute(null));

            s.Tab.ReportSelection(new TextPosition(0, 0), new TextPosition(1, 0));
            Assert.True(s.Main.ExportCommand.CanExecute(null));
            await s.Main.CloseAllAsync();
            Assert.False(s.Main.ExportCommand.CanExecute(null));
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void Export_WritesTheSelection_ToThePickedFile() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenAsync(WriteLog("one\ntwo\nthree\nfour\n"));
        try
        {
            s.Dialogs.ExportTarget = Target;
            s.Tab.ReportSelection(new TextPosition(2, 2), new TextPosition(1, 0));   // reversed: caret before anchor

            await s.Main.ExportCommand.ExecuteAsync(null);

            Assert.Equal([("app-export.log", (string?)_dir.FullName)], s.Dialogs.ExportQuestions);
            Assert.Equal("two\nth\n", File.ReadAllText(Target));
            Assert.Equal($"Exported 2 lines to {Target}", s.Main.StatusMessage);
            Assert.Empty(s.Prompt.Messages);
            Assert.False(s.Tab.IsExporting);
            Assert.Null(s.Tab.Status.Activity);
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void Export_WithoutASelection_WritesTheFilteredLines() => HeadlessApp.RunAsync(async () =>
    {
        var text = new StringBuilder();
        for (int i = 1; i <= 50; i++) text.Append("line ").Append(i).Append(i % 10 == 0 ? " match\n" : "\n");
        var s = await OpenAsync(WriteLog(text.ToString()));
        try
        {
            s.Dialogs.ExportTarget = Target;
            s.Tab.Search.Pattern = "match";
            await s.Tab.RunFindAllCommand.ExecuteAsync(null);
            s.Tab.FilterEnabled = true;
            s.Tab.ReportSelection(new TextPosition(1, 0), new TextPosition(1, 0));

            await s.Main.ExportCommand.ExecuteAsync(null);

            Assert.Equal("line 10 match\nline 20 match\nline 30 match\nline 40 match\nline 50 match\n",
                File.ReadAllText(Target));
            Assert.Equal($"Exported 5 lines to {Target}", s.Main.StatusMessage);
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void Export_WithNothingSelectedAndNoFilter_TellsTheUser_WithoutAskingForAFile() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenAsync(WriteLog("one\ntwo\n"));
        try
        {
            await s.Main.ExportCommand.ExecuteAsync(null);

            Assert.Empty(s.Dialogs.ExportQuestions);
            Assert.Equal([("Export", MainWindowViewModel.NothingToExportMessage)], s.Prompt.Messages);
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void Export_PickerCancelled_WritesNothing() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenAsync(WriteLog("one\ntwo\n"));
        try
        {
            s.Dialogs.ExportTarget = null;
            s.Tab.ReportSelection(new TextPosition(0, 0), new TextPosition(1, 1));

            await s.Main.ExportCommand.ExecuteAsync(null);

            Assert.Single(s.Dialogs.ExportQuestions);
            Assert.Equal(["app.log"], _dir.GetFiles().Select(f => f.Name));
            Assert.Empty(s.Prompt.Messages);
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void Export_ToTheOpenFile_IsRefusedWithAMessage() => HeadlessApp.RunAsync(async () =>
    {
        string path = WriteLog("one\ntwo\n");
        var s = await OpenAsync(path);
        try
        {
            s.Dialogs.ExportTarget = path;
            s.Tab.ReportSelection(new TextPosition(0, 0), new TextPosition(0, 2));

            await s.Main.ExportCommand.ExecuteAsync(null);

            Assert.Equal([("Export failed", ExportService.SameFileMessage)], s.Prompt.Messages);
            Assert.Equal("one\ntwo\n", File.ReadAllText(path));
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void Export_ToAMissingFolder_ReportsTheError_AndLeavesNoFile() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenAsync(WriteLog("one\ntwo\n"));
        try
        {
            s.Dialogs.ExportTarget = Path.Combine(_dir.FullName, "missing", "out.log");
            s.Tab.ReportSelection(new TextPosition(0, 0), new TextPosition(0, 2));

            await s.Main.ExportCommand.ExecuteAsync(null);

            var (title, message) = Assert.Single(s.Prompt.Messages);
            Assert.Equal("Export failed", title);
            Assert.StartsWith($"Cannot export to {s.Dialogs.ExportTarget}: ", message);
            Assert.Equal(["app.log"], _dir.GetFiles().Select(f => f.Name));
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void Export_ShowsProgressInTheStatusBar_AndCanBeCancelled() => HeadlessApp.RunAsync(async () =>
    {
        var text = new StringBuilder();
        for (int i = 0; i < 1_000_000; i++) text.Append("line ").Append(i).Append('\n');
        var s = await OpenAsync(WriteLog(text.ToString()));
        try
        {
            s.Dialogs.ExportTarget = Target;
            s.Tab.ReportSelection(new TextPosition(0, 0), new TextPosition(999_999, TextPosition.LineEnd));

            var export = s.Main.ExportCommand.ExecuteAsync(null);
            Assert.True(s.Tab.IsExporting);
            Assert.Equal("Exporting 0% — Esc to cancel", s.Tab.Status.Activity);
            s.Tab.CancelExport();
            await export;

            Assert.False(s.Tab.IsExporting);
            Assert.Null(s.Tab.Status.Activity);
            Assert.Equal("Export cancelled", s.Main.StatusMessage);
            Assert.Empty(s.Prompt.Messages);
            Assert.Equal(["app.log"], _dir.GetFiles().Select(f => f.Name));
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void EscInTheTextView_CancelsTheExport() => HeadlessApp.RunAsync(async () =>
    {
        var text = new StringBuilder();
        for (int i = 0; i < 1_000_000; i++) text.Append("line ").Append(i).Append('\n');
        string path = WriteLog(text.ToString());
        var main = new MainWindowViewModel();
        var window = new MainWindow { DataContext = main };
        var dialogs = new FakeDialogs { ExportTarget = Target };
        main.Dialogs = dialogs;
        main.Prompt = new FakePrompt();
        window.Show();
        try
        {
            var tab = await main.OpenFileAsync(path);
            Assert.NotNull(tab);
            await tab.Document.WaitForIndexAsync(Ct);
            Dispatcher.UIThread.RunJobs();
            var view = window.GetVisualDescendants().OfType<LogTextView>().Single();
            view.Focus();
            tab.ReportSelection(new TextPosition(0, 0), new TextPosition(999_999, TextPosition.LineEnd));

            var export = main.ExportCommand.ExecuteAsync(null);
            Assert.True(tab.IsExporting);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            await export;

            Assert.Equal(MainWindowViewModel.ExportCancelledMessage, main.StatusMessage);
            Assert.Equal(["app.log"], _dir.GetFiles().Select(f => f.Name));
        }
        finally
        {
            window.Close();
            await main.CloseAllAsync();
        }
    });

    [Fact]
    public void ClosingTheTabMidExport_StopsItSilently_BeforeTheDocumentIsDisposed() => HeadlessApp.RunAsync(async () =>
    {
        var text = new StringBuilder();
        for (int i = 0; i < 10_000; i++) text.Append("line ").Append(i).Append('\n');
        var s = await OpenAsync(WriteLog(text.ToString()));
        try
        {
            File.WriteAllText(Target, "keep me");
            s.Dialogs.ExportTarget = Target;
            var tab = s.Tab;
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? closing = null;            // closing the tab, which ends with the document disposed
            bool closedDuringRead = false;
            var hooked = new HookedTextDocument(tab.Document, n =>
            {
                if (n != 100) return;
                reached.TrySetResult();
                // Stay in this read until the tab is closing, and a while longer: the close (and the document's
                // dispose) must wait for the export to leave the read.
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (!tab.IsDisposed && DateTime.UtcNow < deadline) Thread.Sleep(1);
                Thread.Sleep(500);
                closedDuringRead = Volatile.Read(ref closing)?.IsCompleted == true;
            });
            tab.ExportSourceOverride = hooked;
            tab.ReportSelection(new TextPosition(0, 0), new TextPosition(9_999, TextPosition.LineEnd));

            var export = s.Main.ExportCommand.ExecuteAsync(null);
            await reached.Task;
            var close = s.Main.CloseTabCommand.ExecuteAsync(tab);
            Volatile.Write(ref closing, close);
            await close;
            await export;

            Assert.False(closedDuringRead, "the document was disposed while the export was reading it");
            Assert.Null(hooked.ReadFailure);
            Assert.Empty(s.Prompt.Messages);
            Assert.Equal("keep me", File.ReadAllText(Target));
            Assert.Equal(["app.log", "picked.log"], _dir.GetFiles().Select(f => f.Name).Order());
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void WriteError_ShowsTheMessage_DeletesTheTemp_AndLeavesTheTargetUntouched() => HeadlessApp.RunAsync(async () =>
    {
        var text = new StringBuilder();
        for (int i = 0; i < 10_000; i++) text.Append("line ").Append(i).Append('\n');
        var s = await OpenAsync(WriteLog(text.ToString()));
        try
        {
            File.WriteAllText(Target, "keep me");
            s.Dialogs.ExportTarget = Target;
            s.Tab.ExportStreamWrapper = stream => new FullDiskStream(stream, 1_000);
            s.Tab.ReportSelection(new TextPosition(0, 0), new TextPosition(9_999, TextPosition.LineEnd));

            await s.Main.ExportCommand.ExecuteAsync(null);

            Assert.Equal([("Export failed", $"Cannot export to {Target}: {FullDiskStream.Message}")], s.Prompt.Messages);
            Assert.Equal("keep me", File.ReadAllText(Target));
            Assert.Equal(["app.log", "picked.log"], _dir.GetFiles().Select(f => f.Name).Order());
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void RepeatedRefusedCopies_WhileTheOfferIsOpen_ShowOnlyOnePrompt() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenAsync(WriteLog("one\ntwo\n"), confirm: false);
        try
        {
            var gate = new TaskCompletionSource<bool>();
            s.Prompt.ConfirmGate = gate;
            s.Tab.ReportSelection(new TextPosition(0, 0), new TextPosition(1, 1));

            var first = s.Main.OfferExportSelectionAsync(s.Tab);
            var second = s.Main.OfferExportSelectionAsync(s.Tab);
            var third = s.Main.OfferExportSelectionAsync(s.Tab);

            Assert.True(second.IsCompleted && third.IsCompleted);
            Assert.Single(s.Prompt.Confirms);
            gate.SetResult(false);
            await first;
            Assert.Equal(DocumentViewModel.CopyTooLargeNotice, s.Tab.Notification);

            // Once answered, a later refused copy asks again.
            s.Prompt.ConfirmGate = null;
            await s.Main.OfferExportSelectionAsync(s.Tab);
            Assert.Equal(2, s.Prompt.Confirms.Count);
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void SecondExport_WhileOneRuns_IsRefused() => HeadlessApp.RunAsync(async () =>
    {
        var text = new StringBuilder();
        for (int i = 0; i < 1_000_000; i++) text.Append("line ").Append(i).Append('\n');
        var s = await OpenAsync(WriteLog(text.ToString()));
        try
        {
            s.Dialogs.ExportTarget = Target;
            s.Tab.ReportSelection(new TextPosition(0, 0), new TextPosition(999_999, TextPosition.LineEnd));
            var first = s.Main.ExportCommand.ExecuteAsync(null);

            await s.Main.OfferExportSelectionAsync(s.Tab);

            Assert.Single(s.Dialogs.ExportQuestions);
            Assert.Contains(("Export", MainWindowViewModel.ExportRunningMessage), s.Prompt.Messages);
            s.Tab.CancelExport();
            await first;
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void CopyTooLarge_Accepted_ExportsTheSelection() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenAsync(WriteLog("one\ntwo\nthree\n"));
        try
        {
            s.Dialogs.ExportTarget = Target;
            s.Tab.ReportSelection(new TextPosition(0, 1), new TextPosition(2, TextPosition.LineEnd));

            await s.Main.OfferExportSelectionAsync(s.Tab);

            Assert.Equal([("Copy", "Selection too large to copy — export it to a file instead?")], s.Prompt.Confirms);
            Assert.Equal("ne\ntwo\nthree\n", File.ReadAllText(Target));
            Assert.Null(s.Tab.Notification);
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void CopyTooLarge_Declined_ShowsTheNotice_WithoutAskingForAFile() => HeadlessApp.RunAsync(async () =>
    {
        var s = await OpenAsync(WriteLog("one\ntwo\n"), confirm: false);
        try
        {
            s.Tab.ReportSelection(new TextPosition(0, 0), new TextPosition(1, 1));

            await s.Main.OfferExportSelectionAsync(s.Tab);

            Assert.Single(s.Prompt.Confirms);
            Assert.Empty(s.Dialogs.ExportQuestions);
            Assert.Equal(DocumentViewModel.CopyTooLargeNotice, s.Tab.Notification);
        }
        finally
        {
            await s.Main.CloseAllAsync();
        }
    });

    [Fact]
    public void ExportProgress_IsFormattedForTheStatusBar()
    {
        var status = new StatusBarViewModel();
        status.SetExportProgress(0.427);
        Assert.Equal("Exporting 42% — Esc to cancel", status.Activity);
        status.SetExportProgress(null);
        Assert.Null(status.Activity);
    }
}
