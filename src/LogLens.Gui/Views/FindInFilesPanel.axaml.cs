using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Views;

/// <summary>The Find in Files tab of the sidebar (bound to a <see cref="FindInFilesViewModel"/>): the search form and
/// the results grouped by file. A click or Enter on a result opens its file at the match.</summary>
public partial class FindInFilesPanel : UserControl
{
    public FindInFilesPanel()
    {
        InitializeComponent();
        ResultList.Tapped += (_, e) => Activate((e.Source as Control)?.DataContext as FindInFilesItem);
        ResultList.AddHandler(KeyDownEvent, OnResultKeyDown, RoutingStrategies.Tunnel);
    }

    private void OnResultKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None) return;
        e.Handled = true;   // not the panel's Enter = Search
        Activate(ResultList.SelectedItem as FindInFilesItem);
    }

    private void Activate(FindInFilesItem? item)
    {
        if (item is not null && DataContext is FindInFilesViewModel vm) vm.ActivateCommand.Execute(item);
    }
}
