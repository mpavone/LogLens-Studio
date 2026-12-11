using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Views;

/// <summary>Search bar of a tab (<see cref="SearchViewModel"/>): Enter finds the next match, Shift+Enter the previous
/// one, Esc closes the bar (F3/Shift+F3 and Ctrl+F are window shortcuts). Takes the focus when the view model asks.</summary>
public partial class SearchBar : UserControl
{
    private SearchViewModel? _vm;

    public SearchBar()
    {
        InitializeComponent();
        // Tunnel: the text box must not see Enter or Escape first.
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.FocusRequested -= OnFocusRequested;
        _vm = DataContext as SearchViewModel;
        if (_vm is not null) _vm.FocusRequested += OnFocusRequested;
    }

    /// <summary>The bar may have just been made visible: focus once layout ran (a box not laid out cannot take it).</summary>
    private void OnFocusRequested(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            PatternBox.Focus();
            PatternBox.SelectAll();
        }, DispatcherPriority.Loaded);

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is not { } vm) return;
        switch (e.Key)
        {
            case Key.Enter when e.KeyModifiers == KeyModifiers.None:
                vm.FindNextCommand.Execute(null);
                break;
            case Key.Enter when e.KeyModifiers == KeyModifiers.Shift:
                vm.FindPreviousCommand.Execute(null);
                break;
            case Key.Escape when e.KeyModifiers == KeyModifiers.None:
                vm.CloseCommand.Execute(null);
                break;
            default:
                return;
        }
        e.Handled = true;
    }
}
