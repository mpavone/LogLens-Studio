using System.Text;
using Avalonia.Input;
using Avalonia.Threading;
using LogLens.Core.Folding;
using LogLens.Core.Settings;
using LogLens.Core.Viewing;
using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests;

/// <summary>Folding in the tab model (M5 Task 4): collapse and expand in the formatted and YAML views, levels, the
/// filter, search and go to line into collapsed nodes, copy and export of collapsed rows.</summary>
public sealed class FoldingTests : IDisposable
{
    /// <summary>Formatted: 0 "{", 1 "  \"a\": [", 2 "    1,", 3 "    2", 4 "  ],", 5 "  \"b\": 3", 6 "}".</summary>
    private const string Nested = "{\"a\":[1,2],\"b\":3}\n";

    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-fold-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string NewFile(string name, string content)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    private async Task<(MainWindowViewModel Main, DocumentViewModel Source)> OpenAsync(string path, AppSettings? settings = null)
    {
        var main = new MainWindowViewModel { Settings = settings ?? new AppSettings() };
        var tab = await main.OpenFileAsync(path, ct: Ct);
        Assert.NotNull(tab);
        await tab.FormatReady;
        await tab.Document.WaitForIndexAsync(Ct);
        return (main, tab);
    }

    /// <summary>The formatted view of the selected tab, once the copy document shows all of it and its depths are
    /// known.</summary>
    private static async Task<DocumentViewModel> ToggleOnAsync(MainWindowViewModel main)
    {
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        var formatted = main.SelectedTab!;
        Assert.NotNull(formatted.Session);
        await WaitForCopyAsync(formatted);
        return formatted;
    }

    private static async Task WaitForCopyAsync(DocumentViewModel formatted)
    {
        var session = formatted.Session!;
        await Poll.UntilAsync(() => session.IsComplete, "the first pass");
        string path = formatted.Document.Path;
        // JSON Lines: the lines of every record (the first pass may be complete before the copy document grew).
        long lines = session.Records is { Count: > 0 } records ? records.RangeOf(records.Count - 1) is var (first, count) ? first + count : 0 : 1;
        await Poll.UntilAsync(() => formatted.Document.ByteLength == new FileInfo(path).Length && formatted.Document.IsIndexComplete
                                    && formatted.Document.LineCount >= lines, "the copy document");
        await formatted.Document.WaitForIndexAsync(Ct);
        Dispatcher.UIThread.RunJobs();   // the session's last change is posted to the UI thread
        await Poll.UntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return formatted.Depths is { } d && d.Count == formatted.Document.LineCount;
        }, "the depths");
    }

    private static string Records(int count, Func<int, string> record) =>
        string.Concat(Enumerable.Range(0, count).Select(i => record(i) + "\n"));

    private static void Caret(DocumentViewModel tab, long row) =>
        tab.ReportSelection(new TextPosition(row, 0), new TextPosition(row, 0));

    private static long CaretLine(DocumentViewModel tab) => tab.Rows.DocumentLine(tab.SelectionCaret.Row);

    [Fact]
    public void Collapse_ShowsOneRow_ExpandRestores() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("x.json", Nested));
        var tab = await ToggleOnAsync(main);
        Assert.True(tab.CanFold);
        Assert.Null(tab.Folding);
        Assert.NotNull(tab.FoldSummaries);
        Caret(tab, 1);

        await tab.CollapseNodeCommand.ExecuteAsync(null);
        Assert.NotNull(tab.Folding);
        Assert.Same(tab.Folding, tab.Rows);
        Assert.Equal(4, tab.Rows.RowCount);
        Assert.Equal(1, tab.Rows.DocumentLine(1));
        Assert.Equal(5, tab.Rows.DocumentLine(2));
        Assert.Equal(1, CaretLine(tab));

        tab.ExpandNodeCommand.Execute(null);
        Assert.Null(tab.Folding);
        Assert.IsType<DocumentRowSource>(tab.Rows);
        Assert.Equal(7, tab.Rows.RowCount);
        Assert.Equal(1, CaretLine(tab));
        await main.CloseAllAsync();
    });

    [Fact]
    public void Collapse_InsideTheNode_CollapsesTheEnclosingNode_CaretOnItsOpener() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("x.json", Nested));
        var tab = await ToggleOnAsync(main);
        Caret(tab, 3);   // "    2"

        await tab.CollapseNodeCommand.ExecuteAsync(null);
        Assert.Equal(FoldMarker.Collapsed, tab.Folding!.MarkerOf(1));
        Assert.Equal(1, CaretLine(tab));
        await main.CloseAllAsync();
    });

    [Fact]
    public void ToggleFold_FlipsTheNode() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("x.json", Nested));
        var tab = await ToggleOnAsync(main);

        tab.ToggleFold(1);
        Assert.True(tab.Folding!.IsHidden(2));
        tab.ToggleFold(1);
        Assert.Null(tab.Folding);
        tab.ToggleFold(2);   // opens no node
        Assert.Null(tab.Folding);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Level1_JsonLines_OneRowPerRecord() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("l.jsonl", Records(100, i => $"{{\"i\":{i}}}")));
        var tab = await ToggleOnAsync(main);

        tab.CollapseToLevelCommand.Execute(1);
        var rows = tab.Folding!;
        Assert.Equal(FoldState.None.WithLevel(0).Level, rows.State.Level);
        await Poll.UntilAsync(() => rows.ScanProgress >= 1, "the scan");
        Assert.Equal(100, rows.RowCount);
        var records = tab.CopyRecords!;
        for (int r = 0; r < 100; r++) Assert.Equal(records.RangeOf(r).First, rows.DocumentLine(r));
        await main.CloseAllAsync();
    });

    [Fact]
    public void ExpandAll_DropsTheFoldingRows() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("x.json", Nested));
        var tab = await ToggleOnAsync(main);
        tab.CollapseToLevelCommand.Execute(2);
        Assert.NotNull(tab.Folding);
        Assert.Equal(4, tab.Rows.RowCount);

        tab.CollapseToLevelCommand.Execute(0);
        Assert.Null(tab.Folding);
        Assert.Equal(7, tab.Rows.RowCount);
        await main.CloseAllAsync();
    });

    [Fact]
    public void FindNext_IntoCollapsedNode_ExpandsAndSelects() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("l.jsonl", Records(100, i => $"{{\"i\":{i}}}")));
        var tab = await ToggleOnAsync(main);
        tab.CollapseToLevelCommand.Execute(1);
        var folding = tab.Folding!;
        long line = tab.CopyRecords!.RangeOf(50).First + 1;   // "  \"i\": 50"
        Assert.True(folding.IsHidden(line));

        tab.Search.Pattern = "\"i\": 50";
        await tab.Search.FindNextAsync();
        Assert.Same(folding, tab.Rows);
        Assert.False(folding.IsHidden(line));
        Assert.Equal(line, CaretLine(tab));
        Assert.Equal(new TextPosition(tab.SelectionCaret.Row, 2), tab.SelectionAnchor);
        Assert.True(folding.IsHidden(tab.CopyRecords!.RangeOf(49).First + 1));   // the others stay collapsed
        await main.CloseAllAsync();
    });

    [Fact]
    public void GoToLine_IntoCollapsedNode_Expands() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("x.json", Nested));
        var tab = await ToggleOnAsync(main);
        tab.CollapseToLevelCommand.Execute(2);
        Assert.True(tab.Folding!.IsHidden(3));

        Assert.True(await tab.GoToMatch(3, 4, 1));
        Assert.Equal(3, CaretLine(tab));
        Assert.Equal(new TextPosition(tab.SelectionCaret.Row, 4), tab.SelectionAnchor);
        Assert.False(tab.Folding!.IsHidden(3));
        await main.CloseAllAsync();
    });

    [Fact]
    public void FindAllActivate_IntoCollapsedNode_Expands() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("x.json", Nested));
        var tab = await ToggleOnAsync(main);
        tab.CollapseToLevelCommand.Execute(2);
        tab.Search.Pattern = "2";
        await tab.RunFindAllCommand.ExecuteAsync(null);
        var item = Assert.Single(tab.FindAll.Items);

        await tab.FindAll.ActivateAsync(item);
        Assert.Equal(3, CaretLine(tab));
        Assert.False(tab.Folding!.IsHidden(3));
        await main.CloseAllAsync();
    });

    [Fact]
    public void NextBookmark_IntoCollapsedNode_Expands() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("x.json", Nested));
        var tab = await ToggleOnAsync(main);
        Caret(tab, 3);
        tab.ToggleBookmark();
        Caret(tab, 0);
        tab.CollapseToLevelCommand.Execute(2);

        tab.NextBookmark();
        await Poll.UntilAsync(() => CaretLine(tab) == 3, "the bookmark");
        Assert.False(tab.Folding!.IsHidden(3));
        await main.CloseAllAsync();
    });

    [Fact]
    public void FilterOffRestoresFolding() => HeadlessApp.RunAsync(async () =>
    {
        // Record k: {, "i": k, "o": {, "x": k, }, }, blank.
        var (main, _) = await OpenAsync(NewFile("l.jsonl", Records(100, i => $"{{\"i\":{i},\"o\":{{\"x\":{i}}}}}")));
        var tab = await ToggleOnAsync(main);
        tab.CollapseToLevelCommand.Execute(2);
        var folding = tab.Folding!;
        await Poll.UntilAsync(() => folding.ScanProgress >= 1, "the scan");
        Assert.Equal(100 * 5 - 1, folding.RowCount);
        long first30 = tab.CopyRecords!.RangeOf(30).First;
        Caret(tab, folding.RowOfLine(first30));

        tab.Search.Pattern = "\"i\": 30,";
        await tab.RunFindAllCommand.ExecuteAsync(null);
        tab.FilterEnabled = true;
        Assert.True(tab.FilterEnabled);
        Assert.NotSame(folding, tab.Rows);
        Assert.Equal(first30, CaretLine(tab));
        Assert.True(tab.Rows.RowCount >= 6);   // the whole record, unfolded

        tab.CollapseToLevelCommand.Execute(1);
        Assert.Equal(DocumentViewModel.FoldingWhileFilteredNotice, tab.Status.Navigation);
        Assert.Same(folding, tab.Folding);
        Assert.Equal(1, folding.State.Level ?? -1);   // still level 2 (depth 1): the command changed nothing
        Assert.NotSame(folding, tab.Rows);

        tab.FilterEnabled = false;
        Assert.Same(folding, tab.Rows);
        Assert.Equal(first30, CaretLine(tab));
        await main.CloseAllAsync();
    });

    [Fact]
    public void Copy_CollapsedLine_CopiesTheWholeNode() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("x.json", Nested));
        var tab = await ToggleOnAsync(main);
        tab.ToggleFold(1);
        var rows = tab.Rows;

        var result = await Task.Run(() => SelectionText.Build(tab.Document, rows, rows.Version, new TextPosition(1, 0),
            new TextPosition(1, TextPosition.LineEnd), SelectionText.MaxClipboardChars, null, Ct), Ct);
        Assert.Equal("  \"a\": [\n    1,\n    2\n  ],", result.Text);

        // From the middle of row 0 to the middle of row 2: the hidden lines between come along.
        result = await Task.Run(() => SelectionText.Build(tab.Document, rows, rows.Version, new TextPosition(0, 0),
            new TextPosition(2, 5), SelectionText.MaxClipboardChars, null, Ct), Ct);
        Assert.Equal("{\n  \"a\": [\n    1,\n    2\n  ],\n  \"b\"", result.Text);

        // Too large: the 64 MiB check still applies (here with a tiny limit).
        result = await Task.Run(() => SelectionText.Build(tab.Document, rows, rows.Version, new TextPosition(1, 0),
            new TextPosition(1, TextPosition.LineEnd), 10, null, Ct), Ct);
        Assert.True(result.TooLarge);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Copy_PartOfACollapsedLine_CopiesJustThatText() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("x.json", Nested));
        var tab = await ToggleOnAsync(main);
        tab.ToggleFold(1);   // row 1: "  \"a\": [" and its summary
        var rows = tab.Rows;

        var result = await Task.Run(() => SelectionText.Build(tab.Document, rows, rows.Version, new TextPosition(1, 2),
            new TextPosition(1, 5), SelectionText.MaxClipboardChars, null, Ct), Ct);
        Assert.Equal("\"a\"", result.Text);

        // Up to the end of the line's text: the whole node, from the start of the selection.
        result = await Task.Run(() => SelectionText.Build(tab.Document, rows, rows.Version, new TextPosition(1, 2),
            new TextPosition(1, 8), SelectionText.MaxClipboardChars, null, Ct), Ct);
        Assert.Equal("\"a\": [\n    1,\n    2\n  ],", result.Text);

        // Export of a selection takes the same path.
        string target = Path.Combine(_dir, "part.txt");
        tab.ReportSelection(new TextPosition(1, 2), new TextPosition(1, 5));
        var range = tab.ExportRange()!.Value;
        Assert.Equal(1, await tab.ExportAsync(range.Start, range.End, range.Version, target));
        Assert.Equal("\"a\"\n", File.ReadAllText(target));
        await main.CloseAllAsync();
    });

    [Fact]
    public void Export_FormattedView_ExportsAllLines() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("x.json", Nested));
        var tab = await ToggleOnAsync(main);
        tab.CollapseToLevelCommand.Execute(1);
        Assert.Equal(1, tab.Rows.RowCount);
        Assert.True(tab.CanExport);
        string target = Path.Combine(_dir, "all.txt");

        var range = tab.ExportRange()!.Value;
        Assert.Equal(7, await tab.ExportAsync(range.Start, range.End, range.Version, target));
        Assert.Equal("{\n  \"a\": [\n    1,\n    2\n  ],\n  \"b\": 3\n}\n", File.ReadAllText(target));

        // A selection of the collapsed row exports like copy: the whole node.
        tab.CollapseToLevelCommand.Execute(2);
        tab.ReportSelection(new TextPosition(1, 0), new TextPosition(1, TextPosition.LineEnd));
        range = tab.ExportRange()!.Value;
        Assert.Equal(4, await tab.ExportAsync(range.Start, range.End, range.Version, target));
        Assert.Equal("  \"a\": [\n    1,\n    2\n  ],\n", File.ReadAllText(target));
        await main.CloseAllAsync();
    });

    [Fact]
    public void JsonLinesRestart_ResetsFolding() => HeadlessApp.RunAsync(async () =>
    {
        string path = NewFile("l.jsonl", Records(100, i => $"{{\"index\":{i}}}"));
        var (main, _) = await OpenAsync(path);
        var formatted = await ToggleOnAsync(main);
        formatted.CollapseToLevelCommand.Execute(1);
        Assert.NotNull(formatted.Folding);

        File.WriteAllText(path, Records(60, i => $"{{\"j\":{i}}}"));   // shorter: a reset
        await Poll.UntilAsync(() => !ReferenceEquals(main.SelectedTab, formatted), "the rebuilt tab");
        var rebuilt = main.SelectedTab!;
        Assert.Null(rebuilt.Folding);
        Assert.IsType<DocumentRowSource>(rebuilt.Rows);
        Assert.True(rebuilt.CanFold);
        Assert.NotSame(formatted.Depths, rebuilt.Depths);
        Assert.Null(formatted.Depths);   // disposed with the old tab
        await main.CloseAllAsync();
    });

    [Fact]
    public void YamlView_Collapse_UsesIndentation() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab) = await OpenAsync(NewFile("x.yaml", "a:\n  b: 1\n  c: 2\nd: 3\n"));
        Assert.False(tab.CanFold);
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        Assert.True(tab.IsYamlView);
        Assert.True(tab.CanFold);
        await Poll.UntilAsync(() => tab.Depths is { IsComplete: true }, "the YAML depths");
        Caret(tab, 0);

        await tab.CollapseNodeCommand.ExecuteAsync(null);
        Assert.Equal(2, tab.Rows.RowCount);
        Assert.Equal(0, tab.Rows.DocumentLine(0));
        Assert.Equal(3, tab.Rows.DocumentLine(1));   // Indented: the next shallower line is shown

        await main.ToggleFormattedViewCommand.ExecuteAsync(null);   // the YAML view closes: no folding
        Assert.False(tab.IsYamlView);
        Assert.False(tab.CanFold);
        Assert.Null(tab.Folding);
        Assert.Null(tab.Depths);
        Assert.IsType<DocumentRowSource>(tab.Rows);
        await main.CloseAllAsync();
    });

    [Fact]
    public void FeatureOff_NoFoldCommands() => HeadlessApp.RunAsync(async () =>
    {
        var off = new AppSettings { FormattedView = new FormattedViewSettings { Enabled = false } };
        var (main, tab) = await OpenAsync(NewFile("x.json", Nested), off);
        Assert.False(main.IsFormattedViewEnabled);
        Assert.False(tab.CanFold);
        Assert.Null(tab.Depths);

        tab.CollapseToLevelCommand.Execute(1);
        await tab.CollapseNodeCommand.ExecuteAsync(null);
        tab.ToggleFold(0);
        Assert.Null(tab.Folding);
        Assert.IsType<DocumentRowSource>(tab.Rows);
        await main.CloseAllAsync();
    });

    [Fact]
    public void LevelChange_LargeView_KeepsACaretLineNotScannedYet() => HeadlessApp.RunAsync(async () =>
    {
        // 25,000 records of 4 lines: 100,000 lines, more than the one block scanned on the UI thread.
        var (main, _) = await OpenAsync(NewFile("big.jsonl", Records(25_000, i => $"{{\"i\":{i}}}")));
        var tab = await ToggleOnAsync(main);
        long line = tab.CopyRecords!.RangeOf(24_000).First + 1;   // inside record 24,000
        Caret(tab, line);

        tab.CollapseToLevelCommand.Execute(1);
        await Poll.UntilAsync(() => tab.Rows.RowCount > 0 && CaretLine(tab) == line - 1, "the caret on record 24,000");
        Assert.Equal(24_000, tab.SelectionCaret.Row);

        tab.CollapseToLevelCommand.Execute(0);   // back to the document rows: the line itself
        Assert.Equal(line - 1, CaretLine(tab));
        await main.CloseAllAsync();
    });

    [Fact]
    public void SameState_ChangesNothing() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _) = await OpenAsync(NewFile("x.json", "{\"a\":[1,2],\"b\":[3,4],\"c\":5}\n"));
        var tab = await ToggleOnAsync(main);
        tab.CollapseToLevelCommand.Execute(2);
        long version = tab.Rows.Version;
        Caret(tab, 3);   // line 9 "  \"c\": 5"
        int requests = 0;
        tab.SelectionRequested += (_, _) => requests++;

        tab.CollapseToLevelCommand.Execute(2);   // the same level again: nothing to do
        Assert.Equal(version, tab.Rows.Version);
        Assert.Equal(0, requests);
        Assert.Equal(new TextPosition(3, 0), tab.SelectionCaret);
        await main.CloseAllAsync();
    });

    [Fact]
    public void Chord_CtrlK_ThenDigit_CollapsesToLevel_OtherKeyCancels()
    {
        var chord = new FoldChord();
        var levels = new List<int>();
        Assert.True(chord.OnKeyDown(Key.K, KeyModifiers.Control, KeyModifiers.Control, canFold: true, levels.Add));
        Assert.False(chord.OnKeyDown(Key.LeftCtrl, KeyModifiers.Control, KeyModifiers.Control, canFold: true, levels.Add));
        Assert.True(chord.OnKeyDown(Key.D3, KeyModifiers.None, KeyModifiers.Control, canFold: true, levels.Add));
        Assert.Equal([3], levels);

        Assert.True(chord.OnKeyDown(Key.K, KeyModifiers.Control, KeyModifiers.Control, canFold: true, levels.Add));
        Assert.True(chord.OnKeyDown(Key.NumPad0, KeyModifiers.Control, KeyModifiers.Control, canFold: true, levels.Add));
        Assert.Equal([3, 0], levels);

        Assert.True(chord.OnKeyDown(Key.K, KeyModifiers.Control, KeyModifiers.Control, canFold: true, levels.Add));
        Assert.False(chord.OnKeyDown(Key.A, KeyModifiers.None, KeyModifiers.Control, canFold: true, levels.Add));   // cancels
        Assert.False(chord.OnKeyDown(Key.D1, KeyModifiers.None, KeyModifiers.Control, canFold: true, levels.Add));
        Assert.Equal([3, 0], levels);

        Assert.False(chord.OnKeyDown(Key.K, KeyModifiers.Control, KeyModifiers.Control, canFold: false, levels.Add));
        Assert.False(chord.OnKeyDown(Key.D1, KeyModifiers.None, KeyModifiers.Control, canFold: false, levels.Add));
        Assert.Equal([3, 0], levels);
    }
}
