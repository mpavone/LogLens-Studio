using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using MLogPad.Gui.ViewModels;

namespace MLogPad.Gui.Views;

public partial class MainWindow : Window
{
    private MainWindowViewModel? _vm;

    public MainWindow()
    {
        InitializeComponent();
        // Middle click on a tab header closes it.
        Tabs.AddHandler(PointerReleasedEvent, OnTabsPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        Closed += async (_, _) =>
        {
            if (_vm is { } vm) await vm.CloseAllAsync();
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.ShowMessage = null;
        _vm = DataContext as MainWindowViewModel;
        if (_vm is not null) _vm.ShowMessage = (title, message) => MessageDialog.ShowAsync(this, title, message);
    }

    private void OnTabsPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Middle || _vm is null) return;
        if ((e.Source as Avalonia.Visual)?.FindAncestorOfType<TabItem>(includeSelf: true) is not { DataContext: DocumentViewModel tab })
            return;
        e.Handled = true;
        _vm.CloseTabCommand.Execute(tab);
    }
}
