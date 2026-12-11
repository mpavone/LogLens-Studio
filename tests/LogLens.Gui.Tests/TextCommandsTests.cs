using LogLens.Core.IO;
using LogLens.Gui.Settings;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.TextView;
using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Tests;

/// <summary>The text commands of a tab (context menu and Edit menu): copy, select all, find / find all of the
/// selection.</summary>
public sealed class TextCommandsTests
{
    private const string Text = "x a.b( y\nz a.b( w\n";

    private static async Task<DocumentViewModel> OpenAsync(TempLog log)
    {
        var vm = await DocumentViewModel.OpenAsync(log.Path, LockMode.None, new AppSettings(), CancellationToken.None);
        await vm.Document.WaitForIndexAsync(TestContext.Current.CancellationToken);
        return vm;
    }

    [Fact]
    public void FindSelection_SetsLiteralPatternOpensBarAndSelectsNext() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Text);
        await using var vm = await OpenAsync(log);
        vm.Search.Regex = true;
        vm.ReportSelection(new TextPosition(0, 2), new TextPosition(0, 6), "a.b(");

        await vm.FindSelectionCommand.ExecuteAsync(null);

        Assert.Equal("a.b(", vm.Search.Pattern);
        Assert.False(vm.Search.Regex);
        Assert.True(vm.Search.IsOpen);
        Assert.Equal((new TextPosition(1, 2), new TextPosition(1, 6)), (vm.SelectionAnchor, vm.SelectionCaret));
    });

    [Fact]
    public void FindAllSelection_RunsFindAll() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Text);
        await using var vm = await OpenAsync(log);
        vm.ReportSelection(new TextPosition(0, 2), new TextPosition(0, 6), "a.b(");

        await vm.FindAllSelectionCommand.ExecuteAsync(null);

        Assert.False(vm.FindAll.IsSearching);
        Assert.Equal(2, vm.FindAll.Results!.RowCount);
    });

    [Fact]
    public void FindCommands_DisabledWithoutSearchText() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Text);
        await using var vm = await OpenAsync(log);
        vm.ReportSelection(new TextPosition(0, 0), new TextPosition(1, 1), searchText: null);

        Assert.Null(vm.SelectionSearchText);
        Assert.False(vm.FindSelectionCommand.CanExecute(null));
        Assert.False(vm.FindAllSelectionCommand.CanExecute(null));
        Assert.Equal("Find Selection", vm.FindSelectionLabel);
        Assert.Equal("Find All of Selection", vm.FindAllSelectionLabel);
    });

    [Fact]
    public void SearchTextOver256Chars_IsIgnored() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Text);
        await using var vm = await OpenAsync(log);
        vm.ReportSelection(new TextPosition(0, 0), new TextPosition(0, 257), new string('a', 257));

        Assert.Null(vm.SelectionSearchText);
        Assert.False(vm.FindSelectionCommand.CanExecute(null));
    });

    [Fact]
    public void Labels_TruncateAt30Chars() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Text);
        await using var vm = await OpenAsync(log);
        string text = "0123456789abcdefghijklmnopqrstuvwxyzABCD";   // 40 chars
        vm.ReportSelection(new TextPosition(0, 0), new TextPosition(0, 40), text);

        Assert.Equal("Find \"" + text[..30] + "…\"", vm.FindSelectionLabel);
        Assert.Equal("Find All \"" + text[..30] + "…\"", vm.FindAllSelectionLabel);
        Assert.True(vm.FindSelectionCommand.CanExecute(null));
    });

    [Fact]
    public void Copy_RaisesCopyRequested_OnlyWithSelection() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Text);
        await using var vm = await OpenAsync(log);
        int raised = 0;
        vm.CopyRequested += (_, _) => raised++;

        vm.ReportSelection(new TextPosition(0, 1), new TextPosition(0, 1));
        Assert.False(vm.HasSelection);
        Assert.False(vm.CopyCommand.CanExecute(null));

        vm.ReportSelection(new TextPosition(0, 1), new TextPosition(0, 3));
        Assert.True(vm.HasSelection);
        Assert.True(vm.CopyCommand.CanExecute(null));
        vm.CopyCommand.Execute(null);
        Assert.Equal(1, raised);
    });

    [Fact]
    public void SelectAll_RaisesSelectAllRequested() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Text);
        await using var vm = await OpenAsync(log);
        int raised = 0;
        vm.SelectAllRequested += (_, _) => raised++;

        vm.SelectAllCommand.Execute(null);

        Assert.Equal(1, raised);
    });

    [Fact]
    public void Reload_ClearsSelectionCommands() => HeadlessApp.RunAsync(async () =>
    {
        using var log = new TempLog(Text);
        await using var vm = await OpenAsync(log);
        vm.ReportSelection(new TextPosition(0, 2), new TextPosition(0, 6), "a.b(");

        vm.OnDocumentChangedOnUi(new LogLens.Core.Documents.DocumentChangedEventArgs(
            LogLens.Core.Documents.DocumentChangeKind.Reloaded, 0, 0));

        Assert.False(vm.HasSelection);
        Assert.Null(vm.SelectionSearchText);
        Assert.False(vm.CopyCommand.CanExecute(null));
        Assert.False(vm.FindSelectionCommand.CanExecute(null));
    });
}
