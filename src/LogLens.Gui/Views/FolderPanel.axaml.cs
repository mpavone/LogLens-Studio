using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Views;

/// <summary>The Folder tab of the sidebar (bound to a <see cref="FolderViewModel"/>): a click on a file opens it; a
/// double-click or Enter shows a folder (or opens a file).</summary>
public partial class FolderPanel : UserControl
{
    public FolderPanel()
    {
        InitializeComponent();
        EntryList.Tapped += (_, e) => Run(e.Source as Control, enter: false);
        EntryList.DoubleTapped += (_, e) => Run(e.Source as Control, enter: true);
        EntryList.AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None) return;
        e.Handled = true;
        Run(EntryList.SelectedItem as FolderEntry, enter: true);
    }

    private void Run(Control? source, bool enter) => Run(source?.DataContext as FolderEntry, enter);

    private void Run(FolderEntry? entry, bool enter)
    {
        if (entry is null || DataContext is not FolderViewModel vm) return;
        if (enter) vm.EnterEntryCommand.Execute(entry);
        else vm.OpenEntryCommand.Execute(entry);
    }
}
