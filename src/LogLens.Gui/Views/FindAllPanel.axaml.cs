using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Views;

/// <summary>Find-all panel of a tab (bound to its <see cref="DocumentViewModel"/>): the summary, the cap note, the
/// filter toggle and the virtualized list of matching lines. Double-click or Enter on a result goes to its line.</summary>
public partial class FindAllPanel : UserControl
{
    public FindAllPanel()
    {
        InitializeComponent();
        ResultList.DoubleTapped += (_, e) => Activate(e.Source as Control);
        ResultList.AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None) return;
        e.Handled = true;
        Activate(ResultList.SelectedItem as FindAllItem);
    }

    /// <summary>The result under the pointer (a double-click), else the selected one.</summary>
    private void Activate(Control? source)
    {
        var item = source?.DataContext as FindAllItem ?? ResultList.SelectedItem as FindAllItem;
        Activate(item);
    }

    private void Activate(FindAllItem? item)
    {
        if (item is not null && DataContext is DocumentViewModel vm) vm.FindAll.ActivateCommand.Execute(item);
    }
}
