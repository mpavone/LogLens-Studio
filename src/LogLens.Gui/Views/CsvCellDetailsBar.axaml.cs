using Avalonia;
using Avalonia.Controls;
using LogLens.Gui.Grid;

namespace LogLens.Gui.Views;

/// <summary>
/// Details of the CSV grid's caret cell, below the grid: <c>"Row {r:N0}, {column name}: {text}"</c> with the cell's full
/// text up to 64 KiB (the grid draws at most 4,096 chars, cut to the column). The text is read on the thread pool
/// with <see cref="LogLens.Core.Csv.CsvRecordReader.ReadCell"/>; when the selection moves on before a read finishes,
/// only the latest request is shown.
/// </summary>
public partial class CsvCellDetailsBar : UserControl
{
    public static readonly StyledProperty<CsvGridView?> GridViewProperty =
        AvaloniaProperty.Register<CsvCellDetailsBar, CsvGridView?>(nameof(GridView));

    private CsvGridView? _subscribed;
    private CancellationTokenSource? _readCts;   // the latest read

    public CsvCellDetailsBar() => InitializeComponent();

    /// <summary>The grid whose caret cell is shown.</summary>
    public CsvGridView? GridView
    {
        get => GetValue(GridViewProperty);
        set => SetValue(GridViewProperty, value);
    }

    /// <summary>The shown text (tests); null when no cell is selected.</summary>
    internal string? Text => CellText.Text;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == GridViewProperty && VisualRoot is not null) Subscribe();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Subscribe();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Unsubscribe();
    }

    private void Subscribe()
    {
        Unsubscribe();
        _subscribed = GridView;
        if (_subscribed is not null) _subscribed.SelectionChanged += OnSelectionChanged;
        Refresh();
    }

    private void Unsubscribe()
    {
        if (_subscribed is not null) _subscribed.SelectionChanged -= OnSelectionChanged;
        _subscribed = null;
        _readCts?.Cancel();
        _readCts = null;
    }

    private void OnSelectionChanged(object? sender, EventArgs e) => Refresh();

    /// <summary>Starts reading the caret cell (cancelling the previous read); clears the text without one.</summary>
    private void Refresh()
    {
        _readCts?.Cancel();
        _readCts = null;
        if (_subscribed?.CellSource(_subscribed.Selection.Caret) is not { } source)
        {
            CellText.Text = null;
            return;
        }
        var cts = _readCts = new CancellationTokenSource();
        _ = ReadAsync(source, cts);
    }

    private async Task ReadAsync(GridCellSource source, CancellationTokenSource cts)
    {
        string text;
        try
        {
            text = await Task.Run(source.ReadText, cts.Token);
        }
        catch (Exception)
        {
            return;   // cancelled, or the document or index changed under the read: a newer request follows
        }
        if (cts.IsCancellationRequested || _readCts != cts) return;
        CellText.Text = CsvGridView.DetailsText(source, text);
    }
}
