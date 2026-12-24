using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogLens.Core.Documents;
using LogLens.Core.IO;
using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests;

/// <summary>Go to line, bookmarks, opening files (dialog, already open, drag and drop) and the shortcuts (spec §8).</summary>
public sealed class NavigationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Lines "line {i}"; every <paramref name="every"/>-th line (i % every == every - 1) also has " match".</summary>
    private static TempLog Log(int lines, int every = int.MaxValue)
    {
        var log = new TempLog("");
        using var w = new StreamWriter(log.Path, false, new UTF8Encoding(false), 1 << 20);
        for (int i = 0; i < lines; i++)
        {
            w.Write("line ");
            w.Write(i);
            if (i % every == every - 1) w.Write(" match");
            w.Write('\n');
        }
        return log;
    }

    private static async Task<DocumentViewModel> OpenAsync(TempLog log)
    {
        var vm = await DocumentViewModel.OpenAsync(log.Path, LockMode.None, new AppSettings(), CancellationToken.None);
        await vm.Document.WaitForIndexAsync(Ct);
        return vm;
    }

    private static async Task RenderUntilAsync(Window window, Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            HeadlessApp.Capture(window);
            if (condition()) return;
            if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting for " + what);
            await Task.Delay(5);
        }
    }

    private static async Task<(DocumentViewModel Vm, Window Window, LogTextView View)> ShowAsync(TempLog log)
    {
        var vm = await OpenAsync(log);
        var window = new Window { Width = 800, Height = 600, Content = new DocumentView { DataContext = vm } };
        window.Show();
        var view = window.GetVisualDescendants().OfType<LogTextView>().Single();
        long lines = vm.Document.LineCount;
        await RenderUntilAsync(window, () => view.Viewport.RowCount == lines && view.LastFrame.TextRows > 0, "first frame");
        return (vm, window, view);
    }

    private static long CenteredTop(LogTextView view, long row) => row - (view.Viewport.VisibleRows - 1) / 2;

    // ---- Go to line ----

    [Fact]
    public void GoToLine_CentersTheLine_AndPutsTheCaretAtItsStart() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(1_000);
        var (vm, window, view) = await ShowAsync(log);
        await using var _ = vm;

        Assert.True(await vm.GoToLine(500));
        HeadlessApp.Capture(window);

        Assert.Equal(new TextPosition(499, 0), view.Selection.Caret);
        Assert.Equal(new TextPosition(499, 0), view.Selection.Anchor);
        Assert.Equal(CenteredTop(view, 499), view.Viewport.TopRow);
        Assert.Equal(new TextPosition(499, 0), vm.SelectionCaret);
        window.Close();
    });

    [Fact]
    public void GoToLine_ClampsToTheFirstAndLastLine() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(1_000);
        await using var vm = await OpenAsync(log);

        Assert.True(await vm.GoToLine(0));
        Assert.Equal(new TextPosition(0, 0), vm.SelectionCaret);
        Assert.True(await vm.GoToLine(5_000));
        Assert.Equal(new TextPosition(999, 0), vm.SelectionCaret);
        Assert.True(await vm.GoToLine(-7));
        Assert.Equal(new TextPosition(0, 0), vm.SelectionCaret);
        Assert.True(await vm.GoToLine(long.MaxValue));
        Assert.Equal(new TextPosition(999, 0), vm.SelectionCaret);
    });

    [Fact]
    public void GoToLine_BeyondTheIndexedLines_WaitsForTheIndex_ThenGoes() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(1_000);
        await using var vm = await OpenAsync(log);
        bool complete = false;
        vm.IndexCompleteOverride = () => complete;   // the index "still runs": line 1,500 is not known yet

        var go = vm.GoToLine(1_500);

        Assert.False(go.IsCompleted);
        Assert.Equal(DocumentViewModel.WaitingForIndexNotice, vm.Status.Navigation);
        vm.OnDocumentChangedOnUi(new DocumentChangedEventArgs(DocumentChangeKind.IndexProgress, 0, 0));
        Assert.False(go.IsCompleted);

        complete = true;   // indexing ended with 1,000 lines: the go-to clamps to the last one
        vm.OnDocumentChangedOnUi(new DocumentChangedEventArgs(DocumentChangeKind.IndexCompleted, 0, 0));
        Assert.True(await go);
        Assert.Equal(new TextPosition(999, 0), vm.SelectionCaret);
        Assert.Null(vm.Status.Navigation);
    });

    [Fact]
    public void GoToLine_WaitingForTheIndex_IsCancellable_ByEscInTheView() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(1_000);
        var (vm, window, view) = await ShowAsync(log);
        await using var _ = vm;
        vm.IndexCompleteOverride = () => false;
        view.Select(new TextPosition(10, 2), new TextPosition(10, 2), reveal: false);

        var go = vm.GoToLine(5_000);
        Assert.False(go.IsCompleted);
        view.Focus();
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);

        Assert.False(await go);
        Assert.Null(vm.Status.Navigation);
        Assert.Equal(new TextPosition(10, 2), vm.SelectionCaret);   // not moved
        // A later index change does not move it either.
        vm.IndexCompleteOverride = () => true;
        vm.OnDocumentChangedOnUi(new DocumentChangedEventArgs(DocumentChangeKind.IndexCompleted, 0, 0));
        Assert.Equal(new TextPosition(10, 2), vm.SelectionCaret);
        window.Close();
    });

    [Fact]
    public void GoToLine_ANewGoTo_CancelsTheWaitingOne() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(1_000);
        await using var vm = await OpenAsync(log);
        vm.IndexCompleteOverride = () => false;

        var first = vm.GoToLine(5_000);
        Assert.True(await vm.GoToLine(20));

        Assert.False(await first);
        Assert.Equal(new TextPosition(19, 0), vm.SelectionCaret);
    });

    [Fact]
    public void GoToLine_InTheFilteredView_GoesToTheNearestShownLine() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(10_000, 10);
        await using var vm = await OpenAsync(log);
        vm.Search.Pattern = "match";
        await vm.RunFindAllCommand.ExecuteAsync(null);
        vm.FilterEnabled = true;

        Assert.True(await vm.GoToLine(5_010));   // line 5,010 (0-based 5009) is shown: row 500
        Assert.Equal(new TextPosition(500, 0), vm.SelectionCaret);
        Assert.Null(vm.Status.Navigation);

        Assert.True(await vm.GoToLine(5_005));   // hidden: the next shown line, 5,010
        Assert.Equal(new TextPosition(500, 0), vm.SelectionCaret);
        Assert.Equal("Line 5,005 is not in the filtered view — went to line 5,010", vm.Status.Navigation);

        Assert.True(await vm.GoToLine(9_999_999));   // after the last shown line: the last row
        Assert.Equal(new TextPosition(999, 0), vm.SelectionCaret);
    });

    [Theory]
    [InlineData("500", 500L)]
    [InlineData(" 1,234,567 ", 1_234_567L)]
    [InlineData("1 000", 1_000L)]
    [InlineData("0", 0L)]
    [InlineData("99999999999999999999999", long.MaxValue)]
    [InlineData("", null)]
    [InlineData("-5", null)]
    [InlineData("12a", null)]
    public void GoToLineDialog_ParsesTheNumber(string text, long? expected) =>
        Assert.Equal(expected, GoToLineDialog.Parse(text));

    [Fact]
    public void CtrlG_AsksTheLine_AndGoesThere() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(1_000);
        var dialogs = new FakeDialogs { LineAnswer = 321 };
        var main = new MainWindowViewModel { Dialogs = dialogs };
        var tab = (await main.OpenFileAsync(log.Path))!;
        await tab.Document.WaitForIndexAsync(Ct);
        var window = new MainWindow { DataContext = main };
        main.Dialogs = dialogs;   // the window installs its own dialogs: the fake answers here
        window.Show();
        var view = window.GetVisualDescendants().OfType<LogTextView>().Single();
        await RenderUntilAsync(window, () => view.LastFrame.TextRows > 0, "first frame");
        view.Focus();

        window.KeyPress(Key.G, RawInputModifiers.Control, PhysicalKey.G, "g");
        await Poll.UntilAsync(() => view.Selection.Caret == new TextPosition(320, 0), "line 321");

        Assert.Equal([(1_000L, false)], dialogs.LineQuestions);
        window.Close();
    });

    // ---- Bookmarks ----

    [Fact]
    public void Bookmarks_Toggle_NextAndPrevious_Wrap() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(1_000);
        await using var vm = await OpenAsync(log);
        vm.NextBookmark();
        Assert.Equal(DocumentViewModel.NoBookmarksNotice, vm.Status.Navigation);

        foreach (int line in new[] { 500, 10, 900 })
        {
            await vm.GoToLine(line + 1);
            vm.ToggleBookmark();
        }
        Assert.Equal([10L, 500L, 900L], vm.Bookmarks.ToArray());

        await vm.GoToLine(601);
        vm.NextBookmark();
        Assert.Equal(new TextPosition(900, 0), vm.SelectionCaret);
        vm.NextBookmark();
        Assert.Equal(new TextPosition(10, 0), vm.SelectionCaret);    // wraps to the first
        vm.PreviousBookmark();
        Assert.Equal(new TextPosition(900, 0), vm.SelectionCaret);   // wraps to the last
        vm.PreviousBookmark();
        Assert.Equal(new TextPosition(500, 0), vm.SelectionCaret);

        vm.ToggleBookmark();   // on line 500: removed
        Assert.Equal([10L, 900L], vm.Bookmarks.ToArray());
    });

    [Fact]
    public void Bookmarks_InTheFilteredView_OnlyShownLinesAreVisited() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(1_000, 10);
        await using var vm = await OpenAsync(log);
        foreach (int line in new[] { 19, 25, 49 })   // 25 does not match
        {
            await vm.GoToLine(line + 1);
            vm.ToggleBookmark();
        }
        vm.Search.Pattern = "match";
        await vm.RunFindAllCommand.ExecuteAsync(null);
        vm.FilterEnabled = true;
        await vm.GoToLine(1);

        vm.NextBookmark();
        Assert.Equal(new TextPosition(1, 0), vm.SelectionCaret);   // line 19
        vm.NextBookmark();
        Assert.Equal(new TextPosition(4, 0), vm.SelectionCaret);   // line 49, line 25 skipped
        // Toggling in the filtered view bookmarks the document line.
        vm.NextBookmark();
        await vm.GoToLine(100);                                    // line 99 = row 9
        vm.ToggleBookmark();
        Assert.Equal([19L, 25L, 49L, 99L], vm.Bookmarks.ToArray());
    });

    [Fact]
    public void Bookmarks_ClearedOnReload_WithANotification() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(100);
        await using var vm = await OpenAsync(log);
        await vm.GoToLine(5);
        vm.ToggleBookmark();
        int changes = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(DocumentViewModel.Bookmarks)) changes++; };

        vm.OnDocumentChangedOnUi(new DocumentChangedEventArgs(DocumentChangeKind.Reloaded, 0, 0));

        Assert.Empty(vm.Bookmarks);
        Assert.Equal(1, changes);
        Assert.Equal(DocumentViewModel.ReloadedNotice + DocumentViewModel.BookmarksClearedSuffix, vm.Notification);

        // Without bookmarks the notice is the plain one; rotation clears them too.
        vm.OnDocumentChangedOnUi(new DocumentChangedEventArgs(DocumentChangeKind.Reloaded, 0, 0));
        Assert.Equal(DocumentViewModel.ReloadedNotice, vm.Notification);
        await vm.GoToLine(3);
        vm.ToggleBookmark();
        vm.OnDocumentChangedOnUi(new DocumentChangedEventArgs(DocumentChangeKind.Rotated, 0, 0));
        Assert.Empty(vm.Bookmarks);
        Assert.Equal(DocumentViewModel.RotatedNotice + DocumentViewModel.BookmarksClearedSuffix, vm.Notification);
    });

    private static uint PixelAt(WriteableBitmap frame, int x, int y)
    {
        using var buffer = frame.Lock();
        return (uint)System.Runtime.InteropServices.Marshal.ReadInt32(buffer.Address, y * buffer.RowBytes + 4 * x);
    }

    [Fact]
    public void Bookmarks_AreMarkedInTheGutter() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(100);
        var (vm, window, view) = await ShowAsync(log);
        await using var _ = vm;
        var before = HeadlessApp.Capture(window)!;
        int x = (int)(view.CharWidth / 2), y3 = (int)(3.5 * view.LineHeight), y4 = (int)(4.5 * view.LineHeight);

        await vm.GoToLine(4);   // row 3
        vm.ToggleBookmark();
        Assert.Same(vm.Bookmarks, view.Bookmarks);
        var marked = HeadlessApp.Capture(window)!;

        Assert.NotEqual(PixelAt(before, x, y3), PixelAt(marked, x, y3));
        Assert.Equal(PixelAt(before, x, y4), PixelAt(marked, x, y4));
        vm.ToggleBookmark();
        var cleared = HeadlessApp.Capture(window)!;
        Assert.Equal(PixelAt(before, x, y3), PixelAt(cleared, x, y3));
        window.Close();
    });

    [Fact]
    public void BookmarkShortcuts_CtrlF2_F2_ShiftF2() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(1_000);
        var main = new MainWindowViewModel();
        var tab = (await main.OpenFileAsync(log.Path))!;
        await tab.Document.WaitForIndexAsync(Ct);
        var window = new MainWindow { DataContext = main };
        window.Show();
        var view = window.GetVisualDescendants().OfType<LogTextView>().Single();
        await RenderUntilAsync(window, () => view.LastFrame.TextRows > 0, "first frame");
        view.Focus();
        foreach (int line in new[] { 5, 50 })
        {
            await tab.GoToLine(line + 1);
            HeadlessApp.Capture(window);
            window.KeyPress(Key.F2, RawInputModifiers.Control, PhysicalKey.F2, null);
        }
        Assert.Equal([5L, 50L], tab.Bookmarks.ToArray());

        window.KeyPress(Key.F2, RawInputModifiers.None, PhysicalKey.F2, null);
        Assert.Equal(new TextPosition(5, 0), view.Selection.Caret);
        window.KeyPress(Key.F2, RawInputModifiers.Shift, PhysicalKey.F2, null);
        Assert.Equal(new TextPosition(50, 0), view.Selection.Caret);
        window.Close();
    });

    // ---- Opening files ----

    [Fact]
    public void OpeningAnOpenPath_ActivatesItsTab() => HeadlessApp.RunAsync(async () =>
    {
        using var a = Log(10);
        using var b = Log(10);
        var main = new MainWindowViewModel();
        await main.OpenFilesAsync([a.Path, b.Path]);
        var first = main.Tabs[0];

        string relative = Path.GetRelativePath(Environment.CurrentDirectory, a.Path);
        var again = await main.OpenFileAsync(relative);

        Assert.Same(first, again);
        Assert.Equal(2, main.Tabs.Count);
        Assert.Same(first, main.SelectedTab);
        // Twice in one request: one tab.
        await main.OpenFilesAsync([b.Path, b.Path]);
        Assert.Equal(2, main.Tabs.Count);
        Assert.Same(main.Tabs[1], main.SelectedTab);
        await main.CloseAllAsync();
    });

    [Fact]
    public void CtrlO_PicksFiles_AndOpensEachInATab() => HeadlessApp.RunAsync(async () =>
    {
        using var a = Log(10);
        using var b = Log(10);
        var dialogs = new FakeDialogs { FilesToOpen = [a.Path, b.Path] };
        var main = new MainWindowViewModel();
        var window = new MainWindow { DataContext = main };
        main.Dialogs = dialogs;
        window.Show();
        Dispatcher.UIThread.RunJobs();

        window.KeyPress(Key.O, RawInputModifiers.Control, PhysicalKey.O, "o");
        await Poll.UntilAsync(() => main.Tabs.Count == 2, "two tabs");

        Assert.Equal(1, dialogs.FilePickerCalls);
        Assert.Equal([a.Path, b.Path], main.Tabs.Select(t => t.Path).ToArray());
        window.Close();
        await Poll.UntilAsync(() => main.Tabs.Count == 0, "tabs closed");
    });

    [Fact]
    public void CtrlO_CancelledPicker_OpensNothing() => HeadlessApp.RunAsync(async () =>
    {
        var dialogs = new FakeDialogs();
        var main = new MainWindowViewModel { Dialogs = dialogs };

        await main.OpenCommand.ExecuteAsync(null);

        Assert.Equal(1, dialogs.FilePickerCalls);
        Assert.Empty(main.Tabs);
    });

    [Fact]
    public void DroppingTwoFiles_OpensTwoTabs() => HeadlessApp.RunAsync(async () =>
    {
        using var a = Log(10);
        using var b = Log(10);
        var main = new MainWindowViewModel();
        var window = new MainWindow { DataContext = main };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var data = new DataTransfer();
        foreach (var path in new[] { a.Path, b.Path })
        {
            var file = await window.StorageProvider.TryGetFileFromPathAsync(new Uri(path));
            Assert.NotNull(file);
            data.Add(DataTransferItem.CreateFile(file));
        }
        Assert.True(DragDrop.GetAllowDrop(window));

        var over = new DragEventArgs(DragDrop.DragOverEvent, data, window, new Point(100, 100), KeyModifiers.None)
        {
            DragEffects = DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link,
        };
        window.RaiseEvent(over);
        Assert.Equal(DragDropEffects.Copy, over.DragEffects);
        window.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, window, new Point(100, 100), KeyModifiers.None)
        {
            DragEffects = DragDropEffects.Copy,
        });
        await Poll.UntilAsync(() => main.Tabs.Count == 2, "two tabs");

        Assert.Equal([a.Path, b.Path], main.Tabs.Select(t => t.Path).ToArray());
        window.Close();
        await Poll.UntilAsync(() => main.Tabs.Count == 0, "tabs closed");
    });

    [Fact]
    public void DroppingAFolderAndAFile_OpensTheFile_AndIgnoresTheFolder() => HeadlessApp.RunAsync(async () =>
    {
        using var file = Log(10);
        string dir = Directory.CreateTempSubdirectory("loglens-drop-").FullName;
        try
        {
            var prompt = new FakePrompt();
            var main = new MainWindowViewModel();
            var window = new MainWindow { DataContext = main };
            main.Prompt = prompt;
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var folder = await window.StorageProvider.TryGetFolderFromPathAsync(new Uri(dir));
            var storageFile = await window.StorageProvider.TryGetFileFromPathAsync(new Uri(file.Path));
            Assert.NotNull(folder);
            Assert.NotNull(storageFile);
            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateFile(folder));   // first: its failure would be reported before the file opens
            data.Add(DataTransferItem.CreateFile(storageFile));

            window.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, window, new Point(100, 100), KeyModifiers.None)
            {
                DragEffects = DragDropEffects.Copy,
            });
            await Poll.UntilAsync(() => main.Tabs.Count == 1, "one tab");

            Assert.Equal(file.Path, main.Tabs[0].Path);
            Assert.Empty(prompt.Messages);
            window.Close();
            await Poll.UntilAsync(() => main.Tabs.Count == 0, "tabs closed");
        }
        finally
        {
            Directory.Delete(dir);
        }
    });

    [Fact]
    public void AFailingPickerOrFontDialog_IsReported_NotLost() => HeadlessApp.RunAsync(async () =>
    {
        var prompt = new FakePrompt();
        var dialogs = new FakeDialogs { Failure = new InvalidOperationException("no portal") };
        var main = new MainWindowViewModel { Dialogs = dialogs, Prompt = prompt };

        await main.OpenCommand.ExecuteAsync(null);
        await main.ChangeFontCommand.ExecuteAsync(null);

        Assert.Equal(["Cannot show the file picker: no portal", "Cannot show the font dialog: no portal"],
            prompt.Messages.Select(m => m.Message).ToArray());
        Assert.Empty(main.Tabs);
        Assert.Equal(13, main.Settings.FontSize);
    });

    // ---- Shortcuts ----

    [Fact]
    public void PlatformGestures_UseTheCommandModifier() =>
        HeadlessApp.Run(() =>
        {
            Assert.Equal(new KeyGesture(Key.W, KeyModifiers.Meta),
                PlatformGestures.Remap(new KeyGesture(Key.W, KeyModifiers.Control), KeyModifiers.Meta));
            Assert.Equal(new KeyGesture(Key.F, KeyModifiers.Meta | KeyModifiers.Shift),
                PlatformGestures.Remap(new KeyGesture(Key.F, KeyModifiers.Control | KeyModifiers.Shift), KeyModifiers.Meta));
            Assert.Equal(new KeyGesture(Key.F3, KeyModifiers.Shift),
                PlatformGestures.Remap(new KeyGesture(Key.F3, KeyModifiers.Shift), KeyModifiers.Meta));
            Assert.Equal(new KeyGesture(Key.W, KeyModifiers.Control),
                PlatformGestures.Remap(new KeyGesture(Key.W, KeyModifiers.Control), KeyModifiers.Control));

            // Every Ctrl shortcut of the window and its menu follows the platform (Cmd on macOS).
            var window = new MainWindow { DataContext = new MainWindowViewModel() };
            PlatformGestures.Apply(window, KeyModifiers.Meta);
            var gestures = window.KeyBindings.Select(k => k.Gesture!).ToList();
            Assert.Contains(new KeyGesture(Key.O, KeyModifiers.Meta), gestures);
            Assert.Contains(new KeyGesture(Key.W, KeyModifiers.Meta), gestures);
            Assert.Contains(new KeyGesture(Key.F, KeyModifiers.Meta), gestures);
            Assert.Contains(new KeyGesture(Key.G, KeyModifiers.Meta), gestures);
            Assert.Contains(new KeyGesture(Key.F2, KeyModifiers.Meta), gestures);
            Assert.Contains(new KeyGesture(Key.A, KeyModifiers.Meta | KeyModifiers.Shift), gestures);
            Assert.Contains(new KeyGesture(Key.F, KeyModifiers.Meta | KeyModifiers.Shift), gestures);
            Assert.DoesNotContain(gestures, g => g.KeyModifiers.HasFlag(KeyModifiers.Control));
            var menuGestures = window.GetLogicalDescendants().OfType<MenuItem>().Select(m => m.InputGesture).OfType<KeyGesture>().ToList();
            Assert.Contains(new KeyGesture(Key.O, KeyModifiers.Meta), menuGestures);
            Assert.DoesNotContain(menuGestures, g => g.KeyModifiers.HasFlag(KeyModifiers.Control));
        });

    [Fact]
    public void Menu_HasTheFileViewGoAndSearchItems() => HeadlessApp.Run(() =>
    {
        var window = new MainWindow { DataContext = new MainWindowViewModel() };
        var headers = window.GetLogicalDescendants().OfType<MenuItem>().Select(m => m.Header as string).OfType<string>().ToList();
        foreach (var h in new[] { "_File", "_Open…", "Open _Recent", "_Close Tab", "_Export…", "E_xit", "_View", "_Follow",
                     "F_iltered View", "_Line Numbers", "F_ont…", "_Go", "_Go to Line…", "_Toggle Bookmark", "_Next Bookmark",
                     "_Previous Bookmark", "_Search", "_Find…", "Find _All" })
            Assert.Contains(h, headers);
        var export = window.GetLogicalDescendants().OfType<MenuItem>().Single(m => (m.Header as string) == "_Export…");
        Assert.False(export.Command?.CanExecute(null) ?? true);   // no tab: nothing to export
    });

    [Fact]
    public void CheckMenuItems_FollowTheirState_WhenClicked() => HeadlessApp.Run(() =>
    {
        var main = new MainWindowViewModel();
        var window = new MainWindow { DataContext = main };
        window.Show();
        var item = window.GetLogicalDescendants().OfType<MenuItem>().Single(m => (m.Header as string) == "_Line Numbers");
        Assert.True(item.IsChecked);
        for (int i = 0; i < 3; i++)
        {
            item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(i % 2 == 1, main.ShowLineNumbers);
            Assert.Equal(main.ShowLineNumbers, item.IsChecked);
        }
        main.ShowLineNumbers = true;   // changed elsewhere: the item follows
        Dispatcher.UIThread.RunJobs();
        Assert.True(item.IsChecked);
        window.Close();
    });

    [Fact]
    public void LineNumbers_And_Font_ApplyToTheShownTab() => HeadlessApp.RunAsync(async () =>
    {
        using var log = Log(10);
        string dir = Directory.CreateTempSubdirectory("loglens-settings-").FullName;
        try
        {
            var dialogs = new FakeDialogs { FontAnswer = new FontChoice("DejaVu Sans Mono", 17) };
            var main = new MainWindowViewModel { Store = new SettingsStore(dir) };
            await main.OpenFileAsync(log.Path);
            var window = new MainWindow { DataContext = main };
            main.Dialogs = dialogs;
            window.Show();
            var view = window.GetVisualDescendants().OfType<LogTextView>().Single();
            Assert.True(view.ShowLineNumbers);

            main.ToggleLineNumbersCommand.Execute(null);
            Assert.False(main.ShowLineNumbers);
            Assert.False(view.ShowLineNumbers);

            await main.ChangeFontCommand.ExecuteAsync(null);
            await main.SettingsSaved;
            Assert.Equal(17, view.FontSize);
            Assert.Equal("DejaVu Sans Mono", view.FontFamily?.Name);
            var (saved, _) = new SettingsStore(dir).Load();
            Assert.Equal(17, saved.FontSize);
            Assert.Equal("DejaVu Sans Mono", saved.FontFamily);
            Assert.False(saved.ShowLineNumbers);   // the next start has no line numbers either
            Assert.False(new MainWindowViewModel { Settings = saved }.ShowLineNumbers);
            window.Close();
            await Poll.UntilAsync(() => main.Tabs.Count == 0, "tabs closed");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    });

    /// <summary>Timing: one at a time, apart from the parallel tests (<see cref="SerialCollection"/>).</summary>
    [Collection(SerialCollection.Name)]
    public sealed class Timing
    {
        [Fact]
        [Trait("Category", "Timing")]
        public void GoToLine_InALargeFileStillIndexing_CompletesOnceTheLineIsIndexed() => HeadlessApp.RunAsync(async () =>
        {
            // ~5.9 M lines (~60 MB): the index is still running when the go-to is asked right after the open.
            const int lines = 5_900_000;
            using var log = new TempLog("");
            await Task.Run(() =>
            {
                var one = Encoding.ASCII.GetBytes("l 0123456\n");
                using var fs = new FileStream(log.Path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
                var block = new byte[one.Length * 10_000];
                for (int i = 0; i < 10_000; i++) one.CopyTo(block, i * one.Length);
                for (int i = 0; i < lines / 10_000; i++) fs.Write(block);
            }, Ct);
            var vm = await DocumentViewModel.OpenAsync(log.Path, LockMode.None, new AppSettings(), CancellationToken.None);
            await using var _ = vm;
            bool sawWaiting = false;
            vm.Status.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(StatusBarViewModel.Navigation) && vm.Status.Navigation == DocumentViewModel.WaitingForIndexNotice)
                    sawWaiting = true;
            };
            bool indexedAtCall = vm.Document.LineCount >= lines;

            // Bounded: a regression that never completes the go-to fails instead of hanging the run.
            Assert.True(await vm.GoToLine(lines).WaitAsync(TimeSpan.FromSeconds(30), Ct));

            Assert.Equal(new TextPosition(lines - 1, 0), vm.SelectionCaret);
            Assert.True(indexedAtCall || sawWaiting, "the go-to waited for the index");
            Assert.Null(vm.Status.Navigation);
        });
    }
}
