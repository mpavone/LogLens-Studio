using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Views;

public partial class MainWindow : Window
{
    private MainWindowViewModel? _vm;

    public MainWindow()
    {
        InitializeComponent();
        BuildFoldMenu();
        PlatformGestures.Apply(this, PlatformGestures.CommandModifiers);
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);   // the Ctrl+K, digit chord
        Deactivated += (_, _) => _foldChord.Cancel();
        // Middle click on a tab header closes it.
        Tabs.AddHandler(PointerReleasedEvent, OnTabsPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        ExitItem.Click += (_, _) => Close();
        // Files dropped on the window open in tabs.
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        Closing += OnClosing;
        Closed += async (_, _) =>
        {
            if (_vm is { } vm) await vm.CloseAllAsync();
        };
    }

    /// <summary>Settings saves still queued (recent files, font) are waited for, at most <see cref="SaveFlushBound"/>,
    /// and formatted views are closed (their temporary copies deleted), at most as long again, before the window closes:
    /// the close is deferred once, then repeated.</summary>
    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_savesFlushed || _vm is not { } vm || (vm.SettingsSaved.IsCompleted && !vm.HasFormattedViews)) return;
        e.Cancel = true;
        _savesFlushed = true;
        await vm.FlushSettingsAsync(SaveFlushBound);   // never throws
        var closing = vm.CloseFormattedViewsAsync();   // never throws
        await Task.WhenAny(closing, Task.Delay(SaveFlushBound));
        Close();
    }

    private static readonly TimeSpan SaveFlushBound = TimeSpan.FromSeconds(2);
    private bool _savesFlushed;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.Prompt = null;
            _vm.Dialogs = null;
            _vm.RecentFiles.CollectionChanged -= OnRecentFilesChanged;
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
        }
        _vm = DataContext as MainWindowViewModel;
        if (_vm is not null)
        {
            _vm.Prompt = new DialogPrompt(this);
            _vm.Dialogs = new WindowDialogs(this);
            _vm.RecentFiles.CollectionChanged += OnRecentFilesChanged;
            _vm.PropertyChanged += OnViewModelPropertyChanged;
        }
        BuildRecentMenu();
        UpdateSidebarColumn();
    }

    private void OnRecentFilesChanged(object? sender, NotifyCollectionChangedEventArgs e) => BuildRecentMenu();

    private const double DefaultSidebarWidth = 340;
    private double _sidebarWidth = DefaultSidebarWidth;   // kept while the sidebar is hidden (the splitter changes it)

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsSidebarOpen)) UpdateSidebarColumn();
    }

    /// <summary>The sidebar's column: its width when open, 0 when hidden.</summary>
    private void UpdateSidebarColumn()
    {
        var column = Body.ColumnDefinitions[0];
        bool open = _vm?.IsSidebarOpen ?? false;
        if (!open && column.Width.IsAbsolute && column.Width.Value > 0) _sidebarWidth = column.Width.Value;
        column.Width = new GridLength(open ? _sidebarWidth : 0);
        column.MinWidth = open ? 180 : 0;
    }

    /// <summary>The pending Ctrl+K of the Collapse to Level chord; cancelled when the window loses focus.</summary>
    private readonly FoldChord _foldChord = new();

    /// <summary>Tunnelling, before the focused control: the Ctrl+K, digit chord of View › Fold › Collapse to Level.</summary>
    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        var tab = _vm?.SelectedTab;
        bool canFold = _vm is { IsFormattedViewEnabled: true } && tab is { CanFold: true };
        if (_foldChord.OnKeyDown(e.Key, e.KeyModifiers, PlatformGestures.CommandModifiers, canFold,
                digit => tab!.CollapseToLevelCommand.Execute(digit)))
            e.Handled = true;
    }

    /// <summary>View › Fold: Collapse, Expand, Collapse to Level 1–9 and Expand All, run on the selected tab. Their
    /// gesture texts are shown in the headers: "Ctrl+K, 1" is a chord, and the bracket keys would read "Oem4".</summary>
    private void BuildFoldMenu()
    {
        string command = PlatformGestures.CommandModifiers == KeyModifiers.Meta ? "Cmd" : "Ctrl";
        var items = FoldMenu.Items;
        items.Add(FoldItem("_Collapse", $"{command}+Shift+[ or {command}+Shift+-", () => _vm?.SelectedTab?.CollapseNodeCommand.Execute(null)));
        items.Add(FoldItem("_Expand", $"{command}+Shift+] or {command}+Shift++", () => _vm?.SelectedTab?.ExpandNodeCommand.Execute(null)));
        items.Add(new Separator());
        for (int level = 1; level <= 9; level++)
        {
            int digit = level;
            items.Add(FoldItem($"Collapse to Level _{digit}", $"{command}+K, {digit}",
                () => _vm?.SelectedTab?.CollapseToLevelCommand.Execute(digit)));
        }
        items.Add(FoldItem("Expand _All", $"{command}+K, 0", () => _vm?.SelectedTab?.CollapseToLevelCommand.Execute(0)));
    }

    private static MenuItem FoldItem(string text, string gesture, Action run)
    {
        var gestureText = new TextBlock { Text = gesture, Margin = new Avalonia.Thickness(24, 0, 0, 0), Opacity = 0.7 };
        DockPanel.SetDock(gestureText, Dock.Right);
        var item = new MenuItem { Header = new DockPanel { Children = { gestureText, new Avalonia.Controls.Primitives.AccessText { Text = text } } } };
        item.Click += (_, _) => run();
        return item;
    }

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
        // Files only: a dropped folder (or other item) is ignored, not reported as a file that cannot be opened.
        e.DataTransfer.TryGetFiles() is { } items
            ? items.OfType<IStorageFile>().Select(f => f.TryGetLocalPath()).OfType<string>().ToList()
            : [];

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
