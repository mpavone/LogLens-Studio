using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LogLens.Gui.TextView;
using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests;

/// <summary>The Format Line panel's height: dragging its top edge changes it, within bounds that leave the text room,
/// and the height is kept in the settings for every tab and the next start.</summary>
public sealed class FormatLineResizeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("loglens-flr-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string NewFile()
    {
        string path = Path.Combine(_dir, "a.log");
        File.WriteAllText(path, "first line\n2026-12-17 INFO got {\"id\":5} done\n");
        return path;
    }

    private static async Task<(MainWindowViewModel Main, DocumentViewModel Tab, Window Window, FormatLinePanel Panel)>
        ShowAsync(string path, AppSettings settings, SettingsStore? store = null)
    {
        var main = new MainWindowViewModel { Settings = settings, Store = store };
        var tab = await main.OpenFileAsync(path, ct: Ct);
        Assert.NotNull(tab);
        await tab.FormatReady;
        await tab.Document.WaitForIndexAsync(Ct);
        tab.ReportSelection(new TextPosition(1, 3), new TextPosition(1, 3));
        var window = new Window { Width = 800, Height = 600, DataContext = main, Content = new DocumentView { DataContext = tab } };
        window.Show();
        main.FormatLineCommand.Execute(null);
        await tab.FormatLine.Pending;
        Layout(window);
        return (main, tab, window, window.GetVisualDescendants().OfType<FormatLinePanel>().Single());
    }

    private static void Layout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static void Drag(FormatLinePanel panel, double dy)
    {
        var grip = panel.FindControl<Thumb>("Grip")!;
        grip.RaiseEvent(new VectorEventArgs { RoutedEvent = Thumb.DragDeltaEvent, Vector = new Vector(0, dy) });
        grip.RaiseEvent(new VectorEventArgs { RoutedEvent = Thumb.DragCompletedEvent, Vector = new Vector(0, dy) });
    }

    [Fact]
    public void Default_Is220() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _, window, panel) = await ShowAsync(NewFile(), new AppSettings());
        Assert.Equal(AppSettings.DefaultFormatLineHeight, panel.Height);
        Assert.Equal(220, panel.Bounds.Height);
        window.Close();
        await main.CloseAllAsync();
    });

    [Fact]
    public void DragUp_MakesTaller_AndSavesTheHeight() => HeadlessApp.RunAsync(async () =>
    {
        var store = new SettingsStore(Path.Combine(_dir, "settings"));
        var (main, _, window, panel) = await ShowAsync(NewFile(), new AppSettings(), store);

        Drag(panel, -50);
        Layout(window);

        Assert.Equal(270, panel.Bounds.Height);
        Assert.Equal(270, main.Settings.FormatLineHeight);
        await main.SettingsSaved;
        Assert.Equal(270, store.Load().Settings.FormatLineHeight);   // the next start
        window.Close();
        await main.CloseAllAsync();
    });

    [Fact]
    public void Drag_IsClamped_ToTheMinimumAndToRoomForTheText() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _, window, panel) = await ShowAsync(NewFile(), new AppSettings());

        Drag(panel, 5_000);   // down, past the bottom
        Layout(window);
        Assert.Equal(AppSettings.MinFormatLineHeight, panel.Bounds.Height);
        Assert.Equal(AppSettings.MinFormatLineHeight, main.Settings.FormatLineHeight);

        Drag(panel, -5_000);   // up, past the top
        Layout(window);
        var text = window.GetVisualDescendants().OfType<Panel>().Single(p => p.Name == "TextArea");
        Assert.True(panel.Bounds.Height > 400, $"{panel.Bounds.Height}");
        Assert.Equal(DocumentView.MinTextAreaHeight, text.Bounds.Height, 0.5);
        window.Close();
        await main.CloseAllAsync();
    });

    [Fact]
    public void SavedHeight_IsUsed_AndEveryOpenViewFollowsAChange() => HeadlessApp.RunAsync(async () =>
    {
        var (main, tab, window, panel) = await ShowAsync(NewFile(), new AppSettings { FormatLineHeight = 300 });
        Assert.Equal(300, panel.Bounds.Height);

        // A second view of the tab (a tab switch recreates the view) gets the height dragged in the first.
        Drag(panel, -20);
        var other = new Window { Width = 800, Height = 600, DataContext = main, Content = new DocumentView { DataContext = tab } };
        other.Show();
        Layout(other);
        Assert.Equal(320, other.GetVisualDescendants().OfType<FormatLinePanel>().Single().Bounds.Height);
        other.Close();
        window.Close();
        await main.CloseAllAsync();
    });

    [Fact]
    public void SmallWindow_ShrinksThePanel_AndGivesTheHeightBackWhenLarger() => HeadlessApp.RunAsync(async () =>
    {
        var (main, _, window, panel) = await ShowAsync(NewFile(), new AppSettings { FormatLineHeight = 400 });
        window.Height = 300;
        Layout(window);
        Assert.True(panel.Bounds.Height < 400, $"{panel.Bounds.Height}");
        window.Height = 700;
        Layout(window);
        Assert.Equal(400, panel.Bounds.Height);
        Assert.Equal(400, main.Settings.FormatLineHeight);   // only a drag changes the setting
        window.Close();
        await main.CloseAllAsync();
    });

    [Fact]
    public void SetFormatLineHeight_RoundsClampsAndIgnoresNotFinite()
    {
        var main = new MainWindowViewModel();
        main.SetFormatLineHeight(250.4);
        Assert.Equal(250, main.Settings.FormatLineHeight);
        main.SetFormatLineHeight(1);
        Assert.Equal(AppSettings.MinFormatLineHeight, main.Settings.FormatLineHeight);
        main.SetFormatLineHeight(double.NaN);
        Assert.Equal(AppSettings.MinFormatLineHeight, main.Settings.FormatLineHeight);
        main.SetFormatLineHeight(1e9);
        Assert.Equal(AppSettings.MaxFormatLineHeight, main.Settings.FormatLineHeight);
    }
}
