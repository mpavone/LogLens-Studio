using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using LogLens.Gui.Grid;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;
using LogLens.Gui.Views;
using static LogLens.Gui.Tests.Grid.CsvGridViewTests;

namespace LogLens.Gui.Tests.Grid;

/// <summary>Selection, keyboard navigation, TSV copy, the cell details bar and the cut-cell tooltip of the CSV grid,
/// through real headless input.</summary>
public sealed class CsvGridSelectionTests
{
    private static GridPosition P(long row, int column) => new(row, column);

    private static void Key(Window window, Key key, RawInputModifiers modifiers = RawInputModifiers.None) =>
        window.KeyPress(key, modifiers, PhysicalKey.None, null);

    /// <summary>A file of <paramref name="rows"/> data rows × <paramref name="columns"/> columns ("r{row}c{col}"),
    /// shown focused with its first page drawn.</summary>
    private static async Task<(CsvFixture F, CsvGridView View, Window Window)> OpenAsync(int rows, int columns)
    {
        var sb = new StringBuilder(string.Join(',', Enumerable.Range(0, columns).Select(c => "h" + c))).Append('\n');
        for (int r = 0; r < rows; r++)
            sb.Append(string.Join(',', Enumerable.Range(0, columns).Select(c => $"r{r}c{c}"))).Append('\n');
        var f = await CsvFixture.OpenAsync(sb.ToString(), header: true);
        var view = new CsvGridView
        {
            Document = f.Doc, Index = f.Index, Rows = f.Rows,
            HeaderNames = Enumerable.Range(0, columns).Select(c => "h" + c).ToArray(),
        };
        var window = Show(view);
        view.Focus();
        await RenderUntilAsync(window, () => view.LastFrame.TextRows > 0, "the first page");
        return (f, view, window);
    }

    /// <summary>The centre of a visible cell in the view's (= the window's) coordinates.</summary>
    private static Point CellPoint(CsvGridView view, long row, int column) =>
        new(view.ColumnBorderX(column) - view.ColumnWidth(column) / 2,
            view.RowHeight * (row - view.Viewport.TopRow + 1.5));

    [Fact]
    public void Keys_MoveAndExtend() => HeadlessApp.RunAsync(async () =>
    {
        var (f, view, window) = await OpenAsync(rows: 200, columns: 5);
        using var _ = f;
        int changes = 0;
        view.SelectionChanged += (_, _) => changes++;
        Assert.Equal(P(0, 0), view.Selection.Caret);
        Assert.True(view.Selection.IsSingleCell);

        Key(window, Avalonia.Input.Key.Left);                 // at the first column: stays
        Key(window, Avalonia.Input.Key.Up);
        Assert.Equal(P(0, 0), view.Selection.Caret);
        Key(window, Avalonia.Input.Key.Right);
        Key(window, Avalonia.Input.Key.Down);
        Assert.Equal(P(1, 1), view.Selection.Caret);
        Assert.Equal(P(1, 1), view.Selection.Anchor);
        Assert.Equal(2, changes);

        Key(window, Avalonia.Input.Key.Right, RawInputModifiers.Shift);
        Key(window, Avalonia.Input.Key.Down, RawInputModifiers.Shift);
        Assert.Equal(P(1, 1), view.Selection.Anchor);
        Assert.Equal(P(2, 2), view.Selection.Caret);
        Assert.False(view.Selection.IsSingleCell);
        Key(window, Avalonia.Input.Key.Left, RawInputModifiers.Shift);
        Key(window, Avalonia.Input.Key.Left, RawInputModifiers.Shift);
        Key(window, Avalonia.Input.Key.Up, RawInputModifiers.Shift);
        Key(window, Avalonia.Input.Key.Up, RawInputModifiers.Shift);
        Assert.Equal(P(0, 0), view.Selection.Caret);
        Assert.Equal((P(0, 0), P(1, 1)), view.Selection.Ordered);   // top-left and bottom-right corners

        Key(window, Avalonia.Input.Key.End);                  // last column of the row, selection collapsed
        Assert.Equal(P(0, 4), view.Selection.Caret);
        Assert.True(view.Selection.IsSingleCell);
        Key(window, Avalonia.Input.Key.Home, RawInputModifiers.Shift);
        Assert.Equal((P(0, 0), P(0, 4)), view.Selection.Ordered);
        Key(window, Avalonia.Input.Key.Home);

        int page = view.Viewport.VisibleRows;
        Assert.True(page > 1);
        Key(window, Avalonia.Input.Key.PageDown);
        Assert.Equal(P(page, 0), view.Selection.Caret);
        Assert.True(view.Viewport.TopRow > 0);
        Assert.InRange(page, view.Viewport.TopRow, view.Viewport.TopRow + view.Viewport.VisibleRows - 1);
        Key(window, Avalonia.Input.Key.PageDown, RawInputModifiers.Shift);
        Assert.Equal(P(page, 0), view.Selection.Anchor);
        Assert.Equal(P(2 * page, 0), view.Selection.Caret);
        Key(window, Avalonia.Input.Key.PageUp);
        Key(window, Avalonia.Input.Key.PageUp);
        Key(window, Avalonia.Input.Key.PageUp);
        Assert.Equal(P(0, 0), view.Selection.Caret);
        Assert.Equal(0, view.Viewport.TopRow);

        // Moving far right scrolls the caret column into view.
        view.Width = 300;
        await RenderUntilAsync(window, () => view.Viewport.Width < 300, "the narrow view");
        Key(window, Avalonia.Input.Key.End);
        Assert.True(view.Viewport.HorizontalOffset > 0);
        Assert.True(view.ColumnBorderX(4) <= view.Bounds.Width);
        window.Close();
    });

    [Fact]
    public void Tab_WrapsRows() => HeadlessApp.RunAsync(async () =>
    {
        var (f, view, window) = await OpenAsync(rows: 3, columns: 3);
        using var _ = f;
        Key(window, Avalonia.Input.Key.Tab, RawInputModifiers.Shift);   // the first cell: stays
        Assert.Equal(P(0, 0), view.Selection.Caret);
        Key(window, Avalonia.Input.Key.Tab);
        Key(window, Avalonia.Input.Key.Tab);
        Assert.Equal(P(0, 2), view.Selection.Caret);
        Key(window, Avalonia.Input.Key.Tab);
        Assert.Equal(P(1, 0), view.Selection.Caret);                    // wrapped to the next row
        Assert.True(view.IsFocused);                                    // Tab did not move the focus away
        Key(window, Avalonia.Input.Key.Tab, RawInputModifiers.Shift);
        Assert.Equal(P(0, 2), view.Selection.Caret);                    // wrapped back
        view.Select(P(2, 2), P(2, 2), reveal: true);
        Key(window, Avalonia.Input.Key.Tab);
        Assert.Equal(P(2, 2), view.Selection.Caret);                    // the last cell: stays
        Assert.True(view.IsFocused);
        window.Close();
    });

    [Fact]
    public void CtrlEnd_GoesToLastCell() => HeadlessApp.RunAsync(async () =>
    {
        var (f, view, window) = await OpenAsync(rows: 500, columns: 30);
        using var _ = f;
        Key(window, Avalonia.Input.Key.End, RawInputModifiers.Control);
        Assert.Equal(P(499, 29), view.Selection.Caret);
        Assert.True(view.Selection.IsSingleCell);
        Assert.True(view.Viewport.IsAtEnd);
        Assert.True(view.ColumnBorderX(29) <= view.Bounds.Width);
        await RenderUntilAsync(window, () => view.DrawnCell(499, 29)?.Text == "r499c29", "the last cell");

        Key(window, Avalonia.Input.Key.Home, RawInputModifiers.Control | RawInputModifiers.Shift);
        Assert.Equal(P(499, 29), view.Selection.Anchor);
        Assert.Equal(P(0, 0), view.Selection.Caret);
        Assert.Equal(0, view.Viewport.TopRow);
        Assert.Equal(0, view.Viewport.HorizontalOffset);

        Key(window, Avalonia.Input.Key.Down);
        Key(window, Avalonia.Input.Key.A, RawInputModifiers.Control);
        Assert.Equal((P(0, 0), P(499, 29)), view.Selection.Ordered);
        window.Close();
    });

    [Fact]
    public void Click_ShiftClick_Range() => HeadlessApp.RunAsync(async () =>
    {
        var (f, view, window) = await OpenAsync(rows: 20, columns: 4);
        using var _ = f;
        var a = CellPoint(view, 1, 1);
        window.MouseDown(a, MouseButton.Left);
        window.MouseUp(a, MouseButton.Left);
        Assert.Equal(P(1, 1), view.Selection.Caret);
        Assert.True(view.Selection.IsSingleCell);

        var b = CellPoint(view, 3, 2);
        window.MouseDown(b, MouseButton.Left, RawInputModifiers.Shift);
        window.MouseUp(b, MouseButton.Left, RawInputModifiers.Shift);
        Assert.Equal(P(1, 1), view.Selection.Anchor);
        Assert.Equal(P(3, 2), view.Selection.Caret);

        // A drag selects from the pressed cell to the cell under the pointer.
        var from = CellPoint(view, 0, 0);
        var to = CellPoint(view, 2, 3);
        window.MouseDown(from, MouseButton.Left);
        window.MouseMove(CellPoint(view, 1, 2));
        window.MouseMove(to);
        window.MouseUp(to, MouseButton.Left);
        Assert.Equal(P(0, 0), view.Selection.Anchor);
        Assert.Equal(P(2, 3), view.Selection.Caret);

        // Moving without the button does not change the selection; a header border press still resizes.
        window.MouseMove(CellPoint(view, 5, 0));
        Assert.Equal(P(2, 3), view.Selection.Caret);
        window.Close();
    });

    [Fact]
    public void Copy_RangeAsTsv_QuotesSpecialCells() => HeadlessApp.RunAsync(async () =>
    {
        string big = new string('x', 10_000) + "END";                    // beyond the 4,096-char display cut
        using var f = await CsvFixture.OpenAsync(
            "a,b,c\n" +
            "1,\"x\ty\",plain\n" +
            "2,\"say \"\"hi\"\"\",\"line1\r\nline2\"\n" +
            $"3,,{big}\n" +
            "4,cr\rinside,z\n", header: true);
        var view = new CsvGridView { Document = f.Doc, Index = f.Index, Rows = f.Rows, HeaderNames = ["a", "b", "c"] };
        var window = Show(view);
        view.Focus();
        await RenderUntilAsync(window, () => view.LastFrame.TextRows == 4, "the rows");

        view.Select(P(0, 1), P(3, 2), reveal: false);
        string? text = await view.GetSelectedTextAsync(CancellationToken.None);
        Assert.Equal(
            "\"x\ty\"\tplain\r\n" +
            "\"say \"\"hi\"\"\"\t\"line1\r\nline2\"\r\n" +
            "\t" + big + "\r\n" +
            "\"cr\rinside\"\tz", text);

        // Ctrl+A, Ctrl+C: every data row (never the header) on the clipboard.
        Key(window, Avalonia.Input.Key.A, RawInputModifiers.Control);
        Key(window, Avalonia.Input.Key.C, RawInputModifiers.Control);
        var clipboard = TopLevel.GetTopLevel(view)!.Clipboard!;
        string expected = "1\t\"x\ty\"\tplain\r\n2\t\"say \"\"hi\"\"\"\t\"line1\r\nline2\"\r\n3\t\t" + big + "\r\n4\t\"cr\rinside\"\tz";
        string? pasted = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (pasted != expected && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
            pasted = await clipboard.TryGetTextAsync();
        }
        Assert.Equal(expected, pasted);

        // A single cell copies its text alone; a copy running when the view detaches is cancelled.
        view.Select(P(1, 0), P(1, 0), reveal: false);
        Assert.Equal("2", await view.GetSelectedTextAsync(CancellationToken.None));
        var pending = view.GetSelectedTextAsync(CancellationToken.None);
        window.Close();
        Assert.Null(await pending);
    });

    [Fact]
    public void Copy_TooLarge_RaisesEvent() => HeadlessApp.RunAsync(async () =>
    {
        var (f, view, window) = await OpenAsync(rows: 3, columns: 2);
        using var _ = f;
        int raised = 0;
        view.CopyTooLarge += (_, _) => raised++;
        Assert.Equal(SelectionText.MaxClipboardChars, view.MaxCopyChars);

        view.Select(P(0, 0), P(2, 1), reveal: false);
        string full = "r0c0\tr0c1\r\nr1c0\tr1c1\r\nr2c0\tr2c1";
        view.MaxCopyChars = full.Length;                                 // exactly at the limit: copied
        Assert.Equal(full, await view.GetSelectedTextAsync(CancellationToken.None));
        Assert.Equal(0, raised);

        view.MaxCopyChars = full.Length - 1;
        Assert.Null(await view.GetSelectedTextAsync(CancellationToken.None));
        Assert.Equal(1, raised);
        await view.CopyAsync();                                          // Ctrl+C path: refused, raised again
        Assert.Equal(2, raised);
        window.Close();
    });

    [Fact]
    public void DetailsBar_ShowsFullCell() => HeadlessApp.RunAsync(async () =>
    {
        string huge = new string('h', 70_000);
        using var f = await CsvFixture.OpenAsync($"name,value\nalice,\"two\nlines\"\nbob,{huge},extra\n", header: true);
        var doc = new UiThreadCheckingDocument(f.Doc);
        var view = new CsvGridView { Document = doc, Index = f.Index, Rows = f.Rows, HeaderNames = ["name", "value"] };
        var bar = new CsvCellDetailsBar { GridView = view };
        var panel = new DockPanel();
        DockPanel.SetDock(bar, Dock.Bottom);
        panel.Children.Add(bar);
        panel.Children.Add(view);
        var window = new Window { Width = 800, Height = 600, Content = panel };
        window.Show();
        await RenderUntilAsync(window, () => bar.Text == "Row 1, name: alice", "the first cell");

        view.Select(P(0, 1), P(0, 1), reveal: true);
        await RenderUntilAsync(window, () => bar.Text == "Row 1, value: two\nlines", "the multi-line cell");

        view.Select(P(1, 1), P(1, 1), reveal: true);
        string expected = "Row 2, value: " + new string('h', 65_536);    // full text up to 64 KiB
        await RenderUntilAsync(window, () => bar.Text == expected, "the 64 KiB cell");

        view.Select(P(1, 2), P(1, 2), reveal: true);                     // beyond the header names: the letter
        await RenderUntilAsync(window, () => bar.Text == "Row 2, C: extra", "the unnamed column");

        // The latest selection wins, whatever order the reads finish in.
        view.Select(P(1, 1), P(1, 1), reveal: false);
        view.Select(P(0, 0), P(0, 0), reveal: false);
        await RenderUntilAsync(window, () => bar.Text == "Row 1, name: alice", "the latest cell");
        await Task.Delay(50);
        HeadlessApp.Capture(window);
        Assert.Equal("Row 1, name: alice", bar.Text);

        Assert.Equal(0, doc.UiThreadReads);
        window.Close();
    });

    [Fact]
    public void Tooltip_OnCutCell() => HeadlessApp.RunAsync(async () =>
    {
        string longText = new string('w', 300) + "END";
        using var f = await CsvFixture.OpenAsync($"a,b\nshort,{longText}\n", header: true);
        var doc = new UiThreadCheckingDocument(f.Doc);
        var view = new CsvGridView { Document = doc, Index = f.Index, Rows = f.Rows, HeaderNames = ["a", "b"] };
        var window = Show(view);
        await RenderUntilAsync(window, () => view.DrawnCell(0, 1)?.Collapsed == true, "the cut cell");

        window.MouseMove(CellPoint(view, 0, 1));
        await RenderUntilAsync(window, () => ToolTip.GetTip(view) as string == longText, "the full text tooltip");

        window.MouseMove(CellPoint(view, 0, 0));                          // fits its column: no tooltip
        Assert.Null(ToolTip.GetTip(view));
        await Task.Delay(50);
        HeadlessApp.Capture(window);
        Assert.Null(ToolTip.GetTip(view));

        Assert.Equal(0, doc.UiThreadReads);
        window.Close();
    });
}
