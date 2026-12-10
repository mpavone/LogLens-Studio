using MLogPad.Gui.Tests.TestSupport;
using MLogPad.Gui.ViewModels;
using MLogPad.Gui.Views;

namespace MLogPad.Gui.Tests;

public sealed class AppShellTests
{
    [Fact]
    public void App_WithTwoArgs_OpensTwoTabs() => HeadlessApp.Run(() =>
    {
        var vm = new MainWindowViewModel();
        vm.OpenFiles(["/tmp/one.log", "/tmp/two.log"]);
        var window = new MainWindow { DataContext = vm };
        window.Show();

        Assert.Equal(["one.log", "two.log"], vm.Tabs.Select(t => t.Title).ToArray());
        Assert.Same(vm.Tabs[1], vm.SelectedTab);
        Assert.Equal("MLogPad", window.Title);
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
}
