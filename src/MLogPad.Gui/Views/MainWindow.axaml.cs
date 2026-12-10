using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using MLogPad.Gui.ViewModels;

namespace MLogPad.Gui.Views;

public partial class MainWindow : Window
{
    private MainWindowViewModel? _vm;

    public MainWindow()
    {
        InitializeComponent();
        PlatformGestures.Apply(this, PlatformGestures.CommandModifiers);
        // Middle click on a tab header closes it.
        Tabs.AddHandler(PointerReleasedEvent, OnTabsPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        ExitItem.Click += (_, _) => Close();
        // Files dropped on the window open in tabs.
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        Closed += async (_, _) =>
        {
            if (_vm is { } vm) await vm.CloseAllAsync();
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.Prompt = null;
            _vm.Dialogs = null;
            _vm.RecentFiles.CollectionChanged -= OnRecentFilesChanged;
        }
        _vm = DataContext as MainWindowViewModel;
        if (_vm is not null)
        {
            _vm.Prompt = new DialogPrompt(this);
            _vm.Dialogs = new WindowDialogs(this);
            _vm.RecentFiles.CollectionChanged += OnRecentFilesChanged;
        }
        BuildRecentMenu();
    }

    private void OnRecentFilesChanged(object? sender, NotifyCollectionChangedEventArgs e) => BuildRecentMenu();

    /// <summary>File › Open Recent: one item per recent file (its path), or a disabled "(none)".</summary>
    private void BuildRecentMenu()
    {
        var items = new List<MenuItem>();
        if (_vm is { } vm)
        {
            foreach (var path in vm.RecentFiles)
                items.Add(new MenuItem { Header = path, Command = vm.OpenRecentCommand, CommandParameter = path });
        }
        if (items.Count == 0) items.Add(new MenuItem { Header = "(none)", IsEnabled = false });
        RecentMenu.ItemsSource = items;
    }

    private static IReadOnlyList<string> LocalFiles(DragEventArgs e) =>
        e.DataTransfer.TryGetFiles() is { } files ? files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() : [];

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? e.DragEffects & DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (_vm is not { } vm) return;
        var paths = LocalFiles(e);
        if (paths.Count == 0) return;
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
        _ = vm.OpenFilesAsync(paths);   // reports its own failures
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
