using Avalonia.Controls;
using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Views;

/// <summary><see cref="IUserPrompt"/> shown as <see cref="MessageDialog"/>s over <paramref name="owner"/>.</summary>
internal sealed class DialogPrompt(Window owner) : IUserPrompt
{
    public Task ShowMessageAsync(string title, string message) => MessageDialog.ShowAsync(owner, title, message);

    public Task<bool> ConfirmAsync(string title, string message) => MessageDialog.ConfirmAsync(owner, title, message);
}
