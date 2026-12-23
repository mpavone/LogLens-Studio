using System.Text;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogLens.Core.Folding;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests;

/// <summary>The fold column of the text view (M5 Task 5): markers on the opening lines, a click on one toggles its node,
/// the summary drawn after a collapsed line is not text, and the column stays without line numbers.</summary>
public sealed class FoldingViewTests : IDisposable
{
    /// <summary>Formatted: 0 {, 1 "a": [, 2 1,, 3 2, 4 ], 5 "b": [, 6 3,, 7 4, 8 ], 9 "c": 5, 10 }.</summary>
    private const string TwoArrays = "{\"a\":[1,2],\"b\":[3,4],\"c\":5}\n";

    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-foldv-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The formatted view of <paramref name="content"/> in a shown window, its copy and depths complete.</summary>
    private async Task<(MainWindow Window, MainWindowViewModel Main, DocumentViewModel Tab, LogTextView View)> OpenAsync(
        string name, string content)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        var main = new MainWindowViewModel { Settings = new() };
        var source = await main.OpenFileAsync(path, ct: Ct);
        Assert.NotNull(source);
        await source.FormatReady;
        await source.Document.WaitForIndexAsync(Ct);
        await main.ToggleFormattedViewCommand.ExecuteAsync(null);
        var tab = main.SelectedTab!;
        var session = tab.Session!;
        await Poll.UntilAsync(() => session.IsComplete, "the first pass");
        await Poll.UntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return tab.Document.IsIndexComplete && tab.Depths is { } d && d.Count == tab.Document.LineCount
                && tab.Document.LineCount > 1;
        }, "the copy and its depths");
        var window = new MainWindow { DataContext = main };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var view = window.GetVisualDescendants().OfType<LogTextView>().First(v => v.IsEffectivelyVisible);
        Assert.Same(tab.Rows, view.Rows);
        return (window, main, tab, view);
    }

    /// <summary>Renders until <paramref name="drawn"/> holds for the last frame (the rows arrive in the background).</summary>
    private static async Task RenderUntilAsync(MainWindow window, Func<bool> drawn, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            Dispatcher.UIThread.RunJobs();
            HeadlessApp.Capture(window);
            if (drawn()) return;
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for {what}");
            await Task.Delay(10, Ct);
        }
    }

    /// <summary>Every row of the view was drawn with its text.</summary>
    private static bool AllRowsDrawn(LogTextView view) =>
        view.Rows is { } rows && view.LastFrame.TextRows == rows.RowCount && view.LastFrame.FirstRow == 0;

    private static Point ViewPoint(MainWindow window, LogTextView view, double x, long row) =>
        view.TranslatePoint(new Point(x, (row + 0.5) * view.LineHeight), window)!.Value;

    private static async Task CloseAsync(MainWindow window, MainWindowViewModel main)
    {
        window.Close();
        await main.CloseAllAsync();
    }

    [Fact]
    public void Markers_DrawnForOpeners() => HeadlessApp.RunAsync(async () =>
    {
        var (window, main, _, view) = await OpenAsync("x.json", TwoArrays);
        await RenderUntilAsync(window, () => AllRowsDrawn(view) && view.DrawnFolds.Count > 0, "the rows and markers");

        Assert.Equal([0L, 1L, 5L], view.DrawnFolds.Select(f => f.Line));
        Assert.All(view.DrawnFolds, f => Assert.Equal(FoldMarker.Expanded, f.Marker));
        Assert.All(view.DrawnFolds, f => Assert.Null(f.Suffix));
        await CloseAsync(window, main);
    });

    [Fact]
    public void Click_OnMarker_RaisesToggle_RowCollapses() => HeadlessApp.RunAsync(async () =>
    {
        var (window, main, tab, view) = await OpenAsync("x.json", TwoArrays);
        await RenderUntilAsync(window, () => AllRowsDrawn(view) && view.DrawnFolds.Count > 0, "the rows and markers");
        var raised = new List<long>();
        view.FoldToggleRequested += (_, e) => raised.Add(e.Line);
        var caret = view.Selection.Caret;

        double foldX = view.GutterWidth - view.FoldColumnWidth + view.FoldColumnWidth / 2;
        var p = ViewPoint(window, view, foldX, 1);
        window.MouseDown(p, MouseButton.Left);
        window.MouseUp(p, MouseButton.Left);

        Assert.Equal([1L], raised);
        Assert.Equal(caret, view.Selection.Caret);   // the click is not in the text: the caret stays
        Assert.True(view.Selection.IsEmpty);
        Assert.Equal(FoldMarker.Collapsed, tab.Folding?.MarkerOf(1));
        await RenderUntilAsync(window,
            () => AllRowsDrawn(view) && view.DrawnFolds.Any(f => f.Line == 1 && f.Marker == FoldMarker.Collapsed && f.Suffix is { }),
            "the collapsed row and its suffix");
        var row1 = view.DrawnFolds.Single(f => f.Line == 1);
        Assert.Equal(1, row1.Row);
        Assert.StartsWith(" ", row1.Suffix);
        Assert.Equal([0L, 1L, 5L], view.DrawnFolds.Select(f => f.Line));   // rows: 0, 1, 5, 6, 7, 8, 9, 10
        Assert.Equal(FoldMarker.Expanded, view.DrawnFolds.Single(f => f.Line == 5).Marker);
        await CloseAsync(window, main);
    });

    [Fact]
    public void Click_InText_HitTestsPastTheFoldColumn() => HeadlessApp.RunAsync(async () =>
    {
        var (window, main, _, view) = await OpenAsync("x.json", TwoArrays);
        await RenderUntilAsync(window, () => AllRowsDrawn(view), "the rows");

        var p = ViewPoint(window, view, view.GutterWidth + 4.2 * view.CharWidth, 1);   // "  \"a\": [" between a and "
        window.MouseDown(p, MouseButton.Left);
        window.MouseUp(p, MouseButton.Left);

        Assert.Equal(new TextPosition(1, 4), view.Selection.Caret);
        await CloseAsync(window, main);
    });

    [Fact]
    public void DoubleClick_OnMarker_TogglesOnce() => HeadlessApp.RunAsync(async () =>
    {
        var (window, main, tab, view) = await OpenAsync("x.json", TwoArrays);
        await RenderUntilAsync(window, () => AllRowsDrawn(view) && view.DrawnFolds.Count > 0, "the rows and markers");
        var raised = new List<long>();
        view.FoldToggleRequested += (_, e) => raised.Add(e.Line);
        var caret = view.Selection.Caret;

        double foldX = view.GutterWidth - view.FoldColumnWidth + view.FoldColumnWidth / 2;
        var p = ViewPoint(window, view, foldX, 1);
        window.MouseDown(p, MouseButton.Left);
        window.MouseUp(p, MouseButton.Left);
        window.MouseDown(p, MouseButton.Left);   // the second press of a double click
        window.MouseUp(p, MouseButton.Left);

        Assert.Equal([1L], raised);
        Assert.Equal(FoldMarker.Collapsed, tab.Folding?.MarkerOf(1));
        Assert.Equal(caret, view.Selection.Caret);   // nor does the second press reach the text
        Assert.True(view.Selection.IsEmpty);
        await CloseAsync(window, main);
    });

    [Fact]
    public void Suffix_IsNotSelectable() => HeadlessApp.RunAsync(async () =>
    {
        var (window, main, tab, view) = await OpenAsync("x.json", TwoArrays);
        tab.CollapseToLevelCommand.Execute(1);   // one row: "{" and the summary
        await RenderUntilAsync(window,
            () => view.Rows!.RowCount == 1 && AllRowsDrawn(view) && view.DrawnFolds is [{ Marker: FoldMarker.Collapsed, Suffix: { } }],
            "the collapsed row and its suffix");
        string suffix = view.DrawnFolds[0].Suffix!;

        view.Selection.SelectAll(view.Viewport.RowCount);
        string? text = await view.GetSelectedTextAsync(Ct);

        Assert.Equal("{\n  \"a\": [\n    1,\n    2\n  ],\n  \"b\": [\n    3,\n    4\n  ],\n  \"c\": 5\n}", text);
        Assert.DoesNotContain(suffix.Trim(), text);
        await CloseAsync(window, main);
    });

    [Fact]
    public void FoldColumn_PresentWithoutLineNumbers() => HeadlessApp.RunAsync(async () =>
    {
        var (window, main, _, view) = await OpenAsync("x.json", TwoArrays);
        main.ShowLineNumbers = false;
        await RenderUntilAsync(window, () => AllRowsDrawn(view) && view.DrawnFolds.Count > 0, "the rows and markers");

        Assert.False(view.ShowLineNumbers);
        Assert.Equal(2 * view.CharWidth, view.FoldColumnWidth, 3);
        Assert.Equal(2 * view.CharWidth, view.GutterWidth, 3);   // the text starts after the fold column
        Assert.Equal([0L, 1L, 5L], view.DrawnFolds.Select(f => f.Line));

        main.ShowLineNumbers = true;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal((view.GutterChars + 2 + 2) * view.CharWidth, view.GutterWidth, 3);
        await CloseAsync(window, main);
    });
}
