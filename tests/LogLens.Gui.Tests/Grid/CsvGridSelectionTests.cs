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
            HasHeader = true,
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
        var view = new CsvGridView { HasHeader = true, Document = f.Doc, Index = f.Index, Rows = f.Rows, HeaderNames = ["a", "b", "c"] };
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
        var view = new CsvGridView { HasHeader = true, Document = doc, Index = f.Index, Rows = f.Rows, HeaderNames = ["name", "value"] };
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
        var view = new CsvGridView { HasHeader = true, Document = doc, Index = f.Index, Rows = f.Rows, HeaderNames = ["a", "b"] };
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

    // ---- Carried from Task 7's review ----

    [Fact]
    public void Tooltip_ClearedWhenScrolled() => HeadlessApp.RunAsync(async () =>
    {
        string longText = new string('w', 300);
        var sb = new StringBuilder("a,b\n");
        for (int r = 0; r < 200; r++) sb.Append(r).Append(',').Append(r == 0 ? longText : "x").Append('\n');
        using var f = await CsvFixture.OpenAsync(sb.ToString(), header: true);
        var view = new CsvGridView { HasHeader = true, Document = f.Doc, Index = f.Index, Rows = f.Rows, HeaderNames = ["a", "b"] };
        var window = Show(view);
        await RenderUntilAsync(window, () => view.DrawnCell(0, 1)?.Collapsed == true, "the cut cell");
        window.MouseMove(CellPoint(view, 0, 1));
        await RenderUntilAsync(window, () => ToolTip.GetTip(view) as string == longText, "the tooltip");

        view.Viewport.ScrollRows(50);   // another cell is under the pointer now

        Assert.Null(ToolTip.GetTip(view));
        window.Close();
    });

    [Fact]
    public void HeaderNames_FewerColumns_ClampsSelection() => HeadlessApp.RunAsync(async () =>
    {
        // Record 0 has 2 fields and no record has more: 5 header names make 5 columns, 2 names make 2.
        using var f = await CsvFixture.OpenAsync("a,b\n1,2\n3,4\n", header: true);
        var view = new CsvGridView { HasHeader = true, Document = f.Doc, Index = f.Index, Rows = f.Rows, HeaderNames = ["a", "b", "c", "d", "e"] };
        var window = Show(view);
        await RenderUntilAsync(window, () => view.LastFrame.TextRows == 2, "the rows");
        view.Select(P(0, 1), P(1, 4), reveal: false);
        Assert.Equal(P(1, 4), view.Selection.Caret);

        view.HeaderNames = ["a", "b"];

        Assert.Equal(P(0, 1), view.Selection.Anchor);
        Assert.Equal(P(1, 1), view.Selection.Caret);
        window.Close();
    });

    [Fact]
    public void Copy_EmptyCell_WritesEmptyText() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await CsvFixture.OpenAsync("a,b\n1,\n", header: true);
        var view = new CsvGridView { HasHeader = true, Document = f.Doc, Index = f.Index, Rows = f.Rows, HeaderNames = ["a", "b"] };
        var window = Show(view);
        await RenderUntilAsync(window, () => view.LastFrame.TextRows == 1, "the row");
        var clipboard = TopLevel.GetTopLevel(view)!.Clipboard!;
        await clipboard.SetTextAsync("old");

        view.Select(P(0, 1), P(0, 1), reveal: false);
        await view.CopyAsync();

        Assert.Equal("", await clipboard.TryGetTextAsync() ?? "");
        Assert.NotEqual("old", await clipboard.TryGetTextAsync());
        window.Close();
    });

    [Fact]
    public void Copy_RecordFarBeyondTheBudget_NotDecoded() => HeadlessApp.RunAsync(async () =>
    {
        // A 3 MB record with a 100-char budget: refused from its length (4 bytes per char + 1 MiB slack), unread.
        string huge = new string('z', 3_000_000);
        using var f = await CsvFixture.OpenAsync($"a,b\n1,{huge}\n", header: true);
        var doc = new UiThreadCheckingDocument(f.Doc);   // counts the reads made here, on the UI thread
        var view = new CsvGridView { HasHeader = true, Document = f.Doc, Index = f.Index, Rows = f.Rows, HeaderNames = ["a", "b"] };
        var window = Show(view);
        await RenderUntilAsync(window, () => view.LastFrame.TextRows == 1, "the row");

        var result = CsvGridView.BuildTsv(doc, f.Index, f.Rows, f.Rows.Version, f.Index.Version, P(0, 0), P(0, 0), 100,
            CancellationToken.None);

        Assert.True(result.TooLarge);
        Assert.Null(result.Text);
        Assert.Equal(0, doc.UiThreadReads);
        Assert.Equal("1", CsvGridView.BuildTsv(f.Doc, f.Index, f.Rows, f.Rows.Version, f.Index.Version, P(0, 0), P(0, 0),
            3_000_000, CancellationToken.None).Text);   // with room for it, copied
        window.Close();
    });

    [Fact]
    public void DetailsText_RowNumberWithGroupSeparators()
    {
        // As the status bar and find all: "Row 1,234,567".
        var source = new GridCellSource(null!, null!, 1_234_567, 0, 1_234_567, "name");
        Assert.Equal("Row 1,234,567, name: x", CsvGridView.DetailsText(source, "x"));
    }

    [Fact]
    public void Contains_IsTheSelectedRectangle()
    {
        var selection = new CellSelection();
        selection.Select(P(4, 3), P(2, 1));                  // any direction
        Assert.True(selection.Contains(P(2, 1)));
        Assert.True(selection.Contains(P(3, 2)));
        Assert.True(selection.Contains(P(4, 3)));
        Assert.False(selection.Contains(P(1, 2)));
        Assert.False(selection.Contains(P(3, 4)));
        Assert.False(selection.Contains(P(5, 1)));
    }

    [Fact]
    public void CopyWithHeader_StartsWithTheColumnNames() => HeadlessApp.RunAsync(async () =>
    {
        var (f, view, window) = await OpenAsync(rows: 5, columns: 4);
        using var _ = f;
        view.Select(P(2, 2), P(1, 1), reveal: false);
        Assert.Equal("h1\th2\r\nr1c1\tr1c2\r\nr2c1\tr2c2",
            await view.GetSelectedTextAsync(CancellationToken.None, withHeader: true));
        Assert.Equal("r1c1\tr1c2\r\nr2c1\tr2c2", await view.GetSelectedTextAsync(CancellationToken.None));

        // A name with a tab is quoted as a cell; a missing name is the column letter.
        view.HeaderNames = ["h0", "tab\there"];
        view.Select(P(0, 1), P(0, 3), reveal: false);
        Assert.Equal("\"tab\there\"\tC\tD\r\nr0c1\tr0c2\tr0c3",
            await view.GetSelectedTextAsync(CancellationToken.None, withHeader: true));

        // Ctrl+Shift+C copies with the header.
        view.HeaderNames = ["h0", "h1", "h2", "h3"];
        view.Select(P(0, 3), P(0, 3), reveal: false);
        Key(window, Avalonia.Input.Key.C, RawInputModifiers.Control | RawInputModifiers.Shift);
        var clipboard = TopLevel.GetTopLevel(view)!.Clipboard!;
        string? pasted = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (pasted != "h3\r\nr0c3" && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
            pasted = await clipboard.TryGetTextAsync();
        }
        Assert.Equal("h3\r\nr0c3", pasted);
        window.Close();
    });

    [Fact]
    public void CopyWithHeader_HeaderBeyondTheLimit_IsTooLarge() => HeadlessApp.RunAsync(async () =>
    {
        using var f = await CsvFixture.OpenAsync("a,b\n1,2\n", header: true);
        var result = CsvGridView.BuildTsv(f.Doc, f.Index, f.Rows, f.Rows.Version, f.Index.Version, P(0, 0), P(0, 1), 3,
            CancellationToken.None, headerRow: "a\tb\tc");
        Assert.True(result.TooLarge);
        Assert.Null(result.Text);
    });

    [Fact]
    public void RightClick_OutsideTheSelection_SelectsTheCell_InsideKeepsIt() => HeadlessApp.RunAsync(async () =>
    {
        var (f, view, window) = await OpenAsync(rows: 20, columns: 4);
        using var _ = f;
        view.Select(P(1, 1), P(3, 2), reveal: false);

        var inside = CellPoint(view, 2, 2);
        window.MouseDown(inside, MouseButton.Right);
        window.MouseUp(inside, MouseButton.Right);
        Assert.Equal(P(1, 1), view.Selection.Anchor);
        Assert.Equal(P(3, 2), view.Selection.Caret);

        var outside = CellPoint(view, 5, 0);
        window.MouseDown(outside, MouseButton.Right);
        window.MouseUp(outside, MouseButton.Right);
        Assert.True(view.Selection.IsSingleCell);
        Assert.Equal(P(5, 0), view.Selection.Caret);

        // Moving after a right-click does not drag a selection.
        window.MouseMove(CellPoint(view, 7, 2));
        Assert.Equal(P(5, 0), view.Selection.Caret);
        Assert.True(view.Selection.IsSingleCell);
        window.Close();
    });
}
