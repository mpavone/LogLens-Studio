using Avalonia.Controls;
using LogLens.Gui.Tests.TestSupport;
using LogLens.Gui.Views;

namespace LogLens.Gui.Tests;

/// <summary><see cref="DialogPrompt"/>: the main window's <see cref="ViewModels.IUserPrompt"/>.</summary>
public sealed class DialogPromptTests
{
    [Fact]
    public void ConfirmDialog_YesAndNo() => HeadlessApp.RunAsync(async () =>
    {
        var window = new Window();
        window.Show();
        var prompt = new DialogPrompt(window);

        var asked = prompt.ConfirmAsync("Question", "Go ahead?");
        await Poll.UntilAsync(() => window.OwnedWindows.OfType<MessageDialog>().Any(), "question shown");
        var dialog = window.OwnedWindows.OfType<MessageDialog>().Single();
        Assert.Equal("Go ahead?", dialog.Message);
        dialog.Answer(true);
        Assert.True(await asked);

        asked = prompt.ConfirmAsync("Question", "Again?");
        await Poll.UntilAsync(() => window.OwnedWindows.OfType<MessageDialog>().Any(), "second question shown");
        window.OwnedWindows.OfType<MessageDialog>().Single().Close();   // closing the window is No
        Assert.False(await asked);
        window.Close();
    });
}
