using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Views;

/// <summary>
/// The CSV grid's dialect bar, bound to a <see cref="CsvGridViewModel"/>: delimiter (<c>,</c> <c>;</c> Tab <c>|</c> or
/// one custom character), quote (<c>"</c>, <c>'</c> or none), header row, and the encoding. A delimiter or quote change
/// rebuilds the record index, the header row only renumbers the rows; an encoding change reopens the tab's document
/// through the main window's <see cref="MainWindowViewModel.ChangeEncodingCommand"/>.
/// </summary>
public partial class CsvDialectBar : UserControl
{
    public CsvDialectBar()
    {
        InitializeComponent();
        EncodingBox.SelectionChanged += OnEncodingSelected;
    }

    private async void OnEncodingSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not CsvGridViewModel grid || EncodingBox.SelectedItem is not string choice
            || choice == grid.EncodingChoice)
            return;
        try
        {
            if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel main && main.ChangeEncodingCommand.CanExecute(choice))
                await main.ChangeEncodingCommand.ExecuteAsync(choice);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"CsvDialectBar: encoding change failed: {ex}");
        }
        // Nothing reopened (a failed open, the tab closed or switched meanwhile): the grid is still this one, so the
        // box shows the encoding in use again. A reopened tab brings its own grid.
        if (ReferenceEquals(DataContext, grid) && !grid.IsDisposed && !Equals(EncodingBox.SelectedItem, grid.EncodingChoice))
            EncodingBox.SetCurrentValue(SelectingItemsControl.SelectedItemProperty, grid.EncodingChoice);
    }
}
