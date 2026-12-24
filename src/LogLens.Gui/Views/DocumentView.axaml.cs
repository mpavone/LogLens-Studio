using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using LogLens.Gui.Grid;
using LogLens.Gui.Settings;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Views;

/// <summary>Content of one document tab: a notification bar and the log text view, bound to a
/// <see cref="DocumentViewModel"/>. The view is recreated when tabs are switched, so the scroll position and the
/// selection live in the view model: they are restored when a view model is bound and reported back as they change.
/// In grid mode (a CSV/TSV tab's <see cref="DocumentViewModel.IsGridView"/>) the text gives way to the grid, with the
/// dialect bar above it and the cell details below; the grid's place lives in its <see cref="CsvGridViewModel"/>.</summary>
public partial class DocumentView : UserControl
{
    /// <summary>How long a restored horizontal offset waits for the restored rows to be measured wide enough.</summary>
    private static readonly TimeSpan HorizontalRestoreWindow = TimeSpan.FromSeconds(1);

    private DocumentViewModel? _vm;
    private MainWindowViewModel? _main;
    private double? _pendingHorizontal;      // horizontal offset to restore once the lines are measured
    private DateTime _pendingUntil;
    private long _restoredTop;
    private bool _horizontalPosted;
    private bool _attached;
    private long _seenRows;                  // row count and end state at the previous viewport change
    private bool _seenAtEnd;
    private CsvGridViewModel? _grid;         // the grid bound to CsvGrid (grid mode only)
    private long _seenGridRows;
    private bool _seenGridAtEnd;

    public DocumentView()
    {
        InitializeComponent();
        ApplySettings((Application.Current as App)?.Settings ?? new AppSettings());
        TextView.ViewportChanged += OnViewportChanged;
        TextView.Selection.Changed += OnSelectionChanged;
        TextView.CopyProgress += OnCopyProgress;
        TextView.CopyEnded += (_, _) => _vm?.Status.SetCopyProgress(null);
        TextView.CopyTooLarge += OnCopyTooLarge;
        TextView.LinesRefreshed += (_, _) => ReportMissingSearchText();
        TextView.FoldToggleRequested += (_, e) => _vm?.ToggleFold(e.Line);
        // The user taking over (wheel, keys, scroll bars, clicks) ends the restore of a position kept across a reload.
        foreach (var routed in new RoutedEvent[] { PointerWheelChangedEvent, KeyDownEvent, PointerPressedEvent })
            TextView.AddHandler(routed, OnUserInput, RoutingStrategies.Tunnel, handledEventsToo: true);
        // Esc in the text view cancels a copy (the view handles it) or else a running search, a go-to waiting for the
        // index and an export; Esc in the bar closes it.
        TextView.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None) return;
            _vm?.Search.Cancel();
            _vm?.CancelGoToLine();
            _vm?.CancelExport();
        };
        FormatLinePanel.Grip.DragDelta += OnFormatLineDragDelta;
        FormatLinePanel.Grip.DragCompleted += (_, _) => _main?.SetFormatLineHeight(_formatLineHeight);
        Root.SizeChanged += (_, _) => FormatLinePanel.Height = ClampFormatLineHeight(_formatLineHeight);
        CellDetails.GridView = CsvGrid;
        CsvGrid.ViewportChanged += OnGridViewportChanged;
        CsvGrid.SelectionChanged += (_, _) => _grid?.ReportSelection(CsvGrid.Selection.Anchor, CsvGrid.Selection.Caret);
        CsvGrid.CopyTooLarge += OnCopyTooLarge;   // the export of the selected rows is offered
        GridCopyWithHeaderItem.Click += (_, _) => CsvGrid.CopyInBackground(withHeader: true);
        CsvGrid.HeaderClicked += (_, column) => _grid?.ToggleSort(column);
        GridSortAscendingItem.Click += (_, _) => _grid?.Sort(CsvGrid.Selection.Caret.Column, descending: false);
        GridSortDescendingItem.Click += (_, _) => _grid?.Sort(CsvGrid.Selection.Caret.Column, descending: true);
        GridClearSortItem.Click += (_, _) => _grid?.ClearSort();
        foreach (var routed in new RoutedEvent[] { PointerWheelChangedEvent, KeyDownEvent, PointerPressedEvent })
            CsvGrid.AddHandler(routed, OnGridUserInput, RoutingStrategies.Tunnel, handledEventsToo: true);
        // Esc in the grid (not cancelling a copy) cancels a running search, sort and a go to row waiting for the index.
        CsvGrid.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None) return;
            _vm?.Search.Cancel();
            _grid?.CancelSort();
            _vm?.CancelGoToLine();
        };
    }

    /// <summary>Font (null or blank = the default monospace list), size and tab width.</summary>
    public void ApplySettings(AppSettings settings)
    {
        TextView.FontFamily = string.IsNullOrWhiteSpace(settings.FontFamily) ? null : new FontFamily(settings.FontFamily);
        TextView.FontSize = settings.FontSize;
        TextView.TabWidth = settings.TabWidth;
        CsvGrid.FontFamily = TextView.FontFamily;
        CsvGrid.FontSize = settings.FontSize;
        FormatLinePanel.ApplyFont(TextView.FontFamily ?? LogTextView.DefaultFontFamily, settings.FontSize);
        _formatLineHeight = settings.FormatLineHeight;
        FormatLinePanel.Height = ClampFormatLineHeight(_formatLineHeight);
    }

    /// <summary>The Format Line panel's chosen height: the window being too small for it only shrinks the panel while
    /// it lasts.</summary>
    private double _formatLineHeight = AppSettings.DefaultFormatLineHeight;

    /// <summary>The text (or the grid) keeps at least this height when the Format Line panel is made taller.</summary>
    internal const double MinTextAreaHeight = 80;

    /// <summary>Dragging the panel's top edge up makes it taller; the panel's height follows the pointer.</summary>
    private void OnFormatLineDragDelta(object? sender, VectorEventArgs e)
    {
        _formatLineHeight = ClampFormatLineHeight(FormatLinePanel.Height - e.Vector.Y);
        FormatLinePanel.Height = _formatLineHeight;
    }

    /// <summary><paramref name="height"/> within <see cref="AppSettings.MinFormatLineHeight"/> and the height that leaves
    /// <see cref="MinTextAreaHeight"/> to the text (before the first layout, only the minimum and the maximum apply).</summary>
    private double ClampFormatLineHeight(double height)
    {
        double max = AppSettings.MaxFormatLineHeight;
        if (Root.Bounds.Height > 0)
        {
            double others = Root.Children.OfType<Control>()
                .Where(c => c.IsVisible && c != FormatLinePanel && c != TextArea).Sum(c => c.Bounds.Height);
            max = Math.Min(max, Root.Bounds.Height - others - MinTextAreaHeight);
        }
        return Math.Clamp(height, AppSettings.MinFormatLineHeight, Math.Max(AppSettings.MinFormatLineHeight, max));
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_attached) Bind(DataContext as DocumentViewModel);
    }

    // Bound only while attached: a view left over from an earlier tab switch must not report into the view model.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        BindWindow(TopLevel.GetTopLevel(this)?.DataContext as MainWindowViewModel);
        Bind(DataContext as DocumentViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        BindWindow(null);
        Bind(null);
    }

    /// <summary>In the main window, the font and the line numbers follow its view model (View menu).</summary>
    private void BindWindow(MainWindowViewModel? main)
    {
        if (ReferenceEquals(main, _main)) return;
        if (_main is not null) _main.PropertyChanged -= OnMainPropertyChanged;
        _main = main;
        ExportSelectionItem.Command = main?.ExportCommand;   // File › Export: the selection when there is one
        GridExportSelectionItem.Command = main?.ExportCommand;
        FormatLineItem.Command = main?.FormatLineCommand;
        FormatLineItem.IsVisible = main?.IsFormattedViewEnabled ?? false;
        if (main is null) return;
        main.PropertyChanged += OnMainPropertyChanged;
        ApplySettings(main.Settings);
        TextView.ShowLineNumbers = main.ShowLineNumbers;
    }

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_main is not { } main) return;
        if (e.PropertyName == nameof(MainWindowViewModel.Settings)) ApplySettings(main.Settings);
        else if (e.PropertyName == nameof(MainWindowViewModel.ShowLineNumbers)) TextView.ShowLineNumbers = main.ShowLineNumbers;
        else if (e.PropertyName == nameof(MainWindowViewModel.IsFormattedViewEnabled)) FormatLineItem.IsVisible = main.IsFormattedViewEnabled;
    }

    private void Bind(DocumentViewModel? vm)
    {
        if (ReferenceEquals(vm, _vm)) return;
        if (_vm is { } old)
        {
            old.ScrollToEndRequested -= OnScrollToEndRequested;
            old.ScrollToRowRequested -= OnScrollToRowRequested;
            old.PropertyChanged -= OnViewModelPropertyChanged;
            old.SelectionRequested -= OnSelectionRequested;
            old.Search.PropertyChanged -= OnSearchPropertyChanged;
            old.CopyRequested -= OnCopyRequested;
            old.SelectAllRequested -= OnSelectAllRequested;
            old.Status.SetCopyProgress(null);
        }
        _vm = null;   // the swap below changes the viewport: nothing is reported to either view model
        _pendingHorizontal = null;
        BindGrid(null);
        TextView.Document = vm?.Document;
        TextView.LineLabels = vm?.LineLabels;
        TextView.Colorizer = vm?.Colorizer;
        TextView.Rows = vm?.Rows;
        TextView.Highlighter = vm?.Search.Highlighter;
        TextView.Bookmarks = vm?.Bookmarks;
        TextView.ErrorMarks = vm?.ErrorMarks;
        ShowFolding(vm);
        if (vm is null) return;
        Restore(vm);
        vm.SelectionRequested += OnSelectionRequested;
        vm.Search.PropertyChanged += OnSearchPropertyChanged;
        vm.CopyRequested += OnCopyRequested;
        vm.SelectAllRequested += OnSelectAllRequested;
        vm.ScrollToEndRequested += OnScrollToEndRequested;
        vm.ScrollToRowRequested += OnScrollToRowRequested;
        vm.PropertyChanged += OnViewModelPropertyChanged;
        _seenRows = TextView.Viewport.RowCount;
        _seenAtEnd = TextView.Viewport.IsAtEnd;
        _vm = vm;
        ShowMode();
        ReportMissingSearchText();   // a selection restored while unbound
    }

    /// <summary>Shows the text or (grid mode) the grid of the bound tab; the keyboard focus goes along.</summary>
    private void ShowMode()
    {
        var grid = _vm is { IsGridView: true, Grid: { } g } ? g : null;
        bool focused = IsKeyboardFocusWithin && (TextView.IsKeyboardFocusWithin || CsvGrid.IsKeyboardFocusWithin);
        BindGrid(grid);
        TextView.IsVisible = grid is null;
        GridPanel.IsVisible = grid is not null;
        if (grid is null && _vm is { Follow: true }) TextView.ScrollToEnd();   // it grew while hidden
        if (focused) Dispatcher.UIThread.Post(() => (grid is null ? (Control)TextView : CsvGrid).Focus());
    }

    /// <summary>Binds <see cref="CsvGrid"/> and the dialect bar to <paramref name="grid"/> and restores its place (null:
    /// unbinds, which releases the grid's record cache).</summary>
    private void BindGrid(CsvGridViewModel? grid)
    {
        if (ReferenceEquals(grid, _grid)) return;
        if (_grid is { } old)
        {
            old.PropertyChanged -= OnGridPropertyChanged;
            old.ScrollToRowRequested -= OnGridScrollToRowRequested;
            old.SelectionRequested -= OnGridSelectionRequested;
        }
        _grid = null;   // the swap below changes the viewport and the selection: nothing is reported
        DialectBar.DataContext = grid;
        CsvGrid.Document = grid?.Document;
        CsvGrid.Index = grid?.Index;
        CsvGrid.Rows = grid?.Rows;
        CsvGrid.HeaderNames = grid?.HeaderNames;
        CsvGrid.HasHeader = grid?.Dialect.HasHeader ?? false;
        CsvGrid.SortColumn = grid?.SortColumn;
        CsvGrid.SortDescending = grid?.SortDescending ?? false;
        CsvGrid.Highlighter = grid is null ? null : _vm?.Search.Highlighter;
        CsvGrid.ColumnFilter = grid is null ? null : _vm?.Search.HighlightColumn;
        if (grid is null) return;
        if (_vm is { Follow: true }) CsvGrid.ScrollToEnd();
        else CsvGrid.ScrollToRow(grid.TopRow, ScrollAlign.Top);
        CsvGrid.Select(grid.Caret, grid.Caret, reveal: false);
        grid.PropertyChanged += OnGridPropertyChanged;
        grid.ScrollToRowRequested += OnGridScrollToRowRequested;
        grid.SelectionRequested += OnGridSelectionRequested;
        _seenGridRows = CsvGrid.Viewport.RowCount;
        _seenGridAtEnd = CsvGrid.Viewport.IsAtEnd;
        _grid = grid;
    }

    private void OnGridPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not CsvGridViewModel grid || !ReferenceEquals(grid, _grid)) return;
        switch (e.PropertyName)
        {
            case nameof(CsvGridViewModel.Index): CsvGrid.Index = grid.Index; break;
            case nameof(CsvGridViewModel.Rows): CsvGrid.Rows = grid.Rows; break;
            case nameof(CsvGridViewModel.HeaderNames): CsvGrid.HeaderNames = grid.HeaderNames; break;
            case nameof(CsvGridViewModel.Dialect): CsvGrid.HasHeader = grid.Dialect.HasHeader; break;
            case nameof(CsvGridViewModel.SortColumn): CsvGrid.SortColumn = grid.SortColumn; break;
            case nameof(CsvGridViewModel.SortDescending): CsvGrid.SortDescending = grid.SortDescending; break;
        }
    }

    // As for the text: after the rows the same event brought are taken.
    private void OnGridScrollToRowRequested(object? sender, long row) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(sender, _grid)) return;
            if (_vm is { Follow: true }) CsvGrid.ScrollToEnd();
            else CsvGrid.ScrollToRow(row, ScrollAlign.Top);
        }, DispatcherPriority.Background);

    /// <summary>A search match, a find-all result, a go-to or the filter: the row is scrolled to first (taking the rows
    /// that arrived meanwhile, so a just-learnt row is not clamped away), then the cell selected and revealed.</summary>
    private void OnGridSelectionRequested(object? sender, GridSelection selection)
    {
        if (!ReferenceEquals(sender, _grid)) return;
        CsvGrid.ScrollToRow(selection.Caret.Row, selection.Align);
        CsvGrid.Select(selection.Anchor, selection.Caret, reveal: true);
    }

    /// <summary>Light, like <see cref="OnViewportChanged"/>: reports the top row; follow keeps the last record in view
    /// as records arrive.</summary>
    private void OnGridViewportChanged(object? sender, EventArgs e)
    {
        if (_grid is not { } grid) return;
        var viewport = CsvGrid.Viewport;
        bool grew = viewport.RowCount > _seenGridRows;
        if (_vm is { Follow: true } && grew && _seenGridAtEnd && !viewport.IsAtEnd) PostScrollToEnd(_vm);
        _seenGridRows = viewport.RowCount;
        _seenGridAtEnd = viewport.IsAtEnd;
        grid.ReportViewport(viewport.TopRow);
    }

    /// <summary>A selection made while its row was not loaded (a far search match, a find-all result, a restored
    /// selection) reports its search text once the row's text is there, so the find items become available.</summary>
    private void ReportMissingSearchText()
    {
        if (_vm is not { } vm || vm.SelectionSearchText is not null) return;
        var sel = TextView.Selection;
        if (sel.IsEmpty || sel.Anchor != vm.SelectionAnchor || sel.Caret != vm.SelectionCaret) return;
        if (TextView.SelectionSearchText(DocumentViewModel.MaxSelectionSearchChars) is { } text)
            vm.ReportSelection(sel.Anchor, sel.Caret, text);
    }

    private void Restore(DocumentViewModel vm)
    {
        var viewport = TextView.Viewport;
        if (vm.Follow) TextView.ScrollToEnd();
        else TextView.ScrollToRow(vm.TopRow, ScrollAlign.Top);
        long rows = viewport.RowCount;
        if (vm.SelectionAnchor.Row < rows && vm.SelectionCaret.Row < rows)
            TextView.Selection.Select(vm.SelectionAnchor, vm.SelectionCaret);
        if (vm.HorizontalOffset > 0)
        {
            // The horizontal extent is re-measured as lines are drawn; apply the offset once it fits.
            _pendingHorizontal = vm.HorizontalOffset;
            _pendingUntil = DateTime.UtcNow + HorizontalRestoreWindow;
            _restoredTop = viewport.TopRow;
        }
    }

    /// <summary>Light: may run during layout or rendering. Only copies the state (and queues a pending restore).</summary>
    private void OnViewportChanged(object? sender, EventArgs e)
    {
        if (_vm is not { } vm) return;
        var viewport = TextView.Viewport;
        // Follow: the view takes new rows on its own refresh, which may run after the scroll-to-end request was
        // handled; rows that arrive while the view is at the end keep it there.
        bool grew = viewport.RowCount > _seenRows;
        if (vm.Follow && grew && _seenAtEnd && !viewport.IsAtEnd) PostScrollToEnd(vm);
        _seenRows = viewport.RowCount;
        _seenAtEnd = viewport.IsAtEnd;
        if (_pendingHorizontal is { } h)
        {
            if (viewport.TopRow == _restoredTop && DateTime.UtcNow < _pendingUntil)
            {
                if (!_horizontalPosted && viewport.WidestLine > 0)
                {
                    _horizontalPosted = true;
                    Dispatcher.UIThread.Post(ApplyPendingHorizontal);
                }
                vm.ReportViewport(viewport.TopRow, h, viewport.VisibleRows);
                return;
            }
            _pendingHorizontal = null;   // scrolled away or gave up
        }
        vm.ReportViewport(viewport.TopRow, viewport.HorizontalOffset, viewport.VisibleRows);
    }

    private void ApplyPendingHorizontal()
    {
        _horizontalPosted = false;
        if (_pendingHorizontal is not { } h) return;
        TextView.Viewport.SetHorizontal(h);
        if (TextView.Viewport.HorizontalOffset >= h - 0.5) _pendingHorizontal = null;
    }

    /// <summary>The user took over the text view. A key already handled while tunnelling (the window's Ctrl+K, digit
    /// chord) is not the user moving: it must not cancel the place the fold change it ran still awaits.</summary>
    private void OnUserInput(object? sender, RoutedEventArgs e)
    {
        if (e is KeyEventArgs { Handled: true }) return;
        _vm?.OnUserScrolled();
    }

    private void OnGridUserInput(object? sender, RoutedEventArgs e) => _vm?.OnGridUserInput();

    private void OnSelectionChanged(object? sender, EventArgs e) =>
        _vm?.ReportSelection(TextView.Selection.Anchor, TextView.Selection.Caret,
            TextView.SelectionSearchText(DocumentViewModel.MaxSelectionSearchChars));

    private void OnCopyRequested(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _vm)) return;
        if (_grid is not null) CsvGrid.CopyInBackground();
        else TextView.CopyInBackground();
    }

    private void OnSelectAllRequested(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _vm)) return;
        if (_grid is not null) CsvGrid.SelectAll();
        else TextView.Selection.SelectAll(TextView.Viewport.RowCount);
    }

    /// <summary>A copy refused by the clipboard limit: in the main window, the export of the selection is offered.</summary>
    private void OnCopyTooLarge(object? sender, EventArgs e)
    {
        if (_vm is not { } vm) return;
        if (_main is { } main) _ = main.OfferExportSelectionAsync(vm);   // never throws
        else vm.OnCopyTooLarge();
    }

    private void OnCopyProgress(object? sender, double fraction)
    {
        // Progress callbacks are posted; one may arrive after the copy ended.
        if (TextView.IsCopying) _vm?.Status.SetCopyProgress(fraction);
    }

    // The row source's change for the same event is posted at normal priority: scroll after the view took the new rows.
    private void OnScrollToEndRequested(object? sender, EventArgs e)
    {
        if (sender is DocumentViewModel vm) PostScrollToEnd(vm);
    }

    private void PostScrollToEnd(DocumentViewModel vm) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(vm, _vm)) return;
            if (_grid is not null) CsvGrid.ScrollToEnd();
            else TextView.ScrollToEnd();
        }, DispatcherPriority.Background);

    private void OnScrollToRowRequested(object? sender, long row) =>
        Dispatcher.UIThread.Post(() => { if (ReferenceEquals(sender, _vm)) TextView.ScrollToRow(row, ScrollAlign.Top); },
            DispatcherPriority.Background);

    private void OnSelectionRequested(object? sender, EventArgs e)
    {
        if (sender is not DocumentViewModel vm || !ReferenceEquals(vm, _vm)) return;
        // Centered (a find-all result, a filter toggle): the row goes to the middle first, so the reveal below only
        // scrolls horizontally.
        if (vm.SelectionRevealAlign == ScrollAlign.Center) TextView.ScrollToRow(vm.SelectionCaret.Row, ScrollAlign.Center);
        TextView.Select(vm.SelectionAnchor, vm.SelectionCaret, reveal: true);
    }

    private void OnSearchPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is not { } vm || !ReferenceEquals(sender, vm.Search)) return;
        if (e.PropertyName == nameof(SearchViewModel.Highlighter))
        {
            TextView.Highlighter = vm.Search.Highlighter;
            if (_grid is not null) CsvGrid.Highlighter = vm.Search.Highlighter;
        }
        else if (e.PropertyName == nameof(SearchViewModel.HighlightColumn))
        {
            if (_grid is not null) CsvGrid.ColumnFilter = vm.Search.HighlightColumn;
        }
        else if (e.PropertyName == nameof(SearchViewModel.IsOpen) && !vm.Search.IsOpen
                 && (SearchBar.IsKeyboardFocusWithin || TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is null))
        {
            // Closing the bar hands the keyboard back to the text, or the grid.
            if (_grid is not null) CsvGrid.Focus();
            else TextView.Focus();
        }
    }

    /// <summary>The fold column, markers and summaries of <paramref name="vm"/>'s view; none while the filter shows its
    /// rows (folding is not available there) or without a tab.</summary>
    private void ShowFolding(DocumentViewModel? vm)
    {
        bool shown = vm is { FilterEnabled: false };
        TextView.FoldDepths = shown ? vm!.Depths : null;
        TextView.FoldRows = shown ? vm!.Folding : null;
        TextView.FoldSummaries = shown ? vm!.FoldSummaries : null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not DocumentViewModel vm || !ReferenceEquals(vm, _vm)) return;
        if (e.PropertyName == nameof(DocumentViewModel.Rows))
        {
            // The same rows renumbered (a fold change): synced at once, before the selection that follows.
            if (ReferenceEquals(TextView.Rows, vm.Rows)) TextView.SyncRowsNow();
            else TextView.Rows = vm.Rows;
        }
        else if (e.PropertyName == nameof(DocumentViewModel.Bookmarks)) TextView.Bookmarks = vm.Bookmarks;
        else if (e.PropertyName == nameof(DocumentViewModel.Colorizer)) TextView.Colorizer = vm.Colorizer;
        else if (e.PropertyName == nameof(DocumentViewModel.ErrorMarks)) TextView.ErrorMarks = vm.ErrorMarks;
        else if (e.PropertyName is nameof(DocumentViewModel.Depths) or nameof(DocumentViewModel.Folding)
                 or nameof(DocumentViewModel.FoldSummaries) or nameof(DocumentViewModel.FilterEnabled))
            ShowFolding(vm);
        else if (e.PropertyName is nameof(DocumentViewModel.IsGridView) or nameof(DocumentViewModel.Grid)) ShowMode();
    }
}
