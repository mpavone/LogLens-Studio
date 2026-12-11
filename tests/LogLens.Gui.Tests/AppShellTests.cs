using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.ViewModels;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests;

public sealed class AppShellTests
{
    [Fact]
    public void App_WithTwoArgs_OpensTwoTabs() => HeadlessApp.RunAsync(async () =>
    {
        using var one = new TempLog("1\n");
        using var two = new TempLog("2\n");
        var vm = new MainWindowViewModel();
        await vm.OpenFilesAsync([one.Path, two.Path]);
        var window = new MainWindow { DataContext = vm };
        window.Show();

        Assert.Equal([Path.GetFileName(one.Path), Path.GetFileName(two.Path)], vm.Tabs.Select(t => t.Title).ToArray());
        Assert.Same(vm.Tabs[1], vm.SelectedTab);
        Assert.Equal("LogLens Studio", window.Title);
        var tabs = vm.Tabs.ToList();
        window.Close();
        await Poll.UntilAsync(() => tabs.All(t => t.IsDisposed), "tabs disposed on window close");
    });

    [Fact]
    public void MainWindow_RendersFrame() => HeadlessApp.Run(() =>
    {
        var window = new MainWindow { DataContext = new MainWindowViewModel() };
        window.Show();
        var frame = HeadlessApp.Capture(window);
        Assert.NotNull(frame);
        Assert.True(frame!.PixelSize.Width > 0 && frame.PixelSize.Height > 0);
    });

    [Fact]
    public void MainWindow_HasIcon() => HeadlessApp.Run(() =>
    {
        var window = new MainWindow { DataContext = new MainWindowViewModel() };
        Assert.NotNull(window.Icon);
    });
}
