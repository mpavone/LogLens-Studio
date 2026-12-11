namespace LogLens.Gui.ViewModels;

/// <summary>Asks the user something or tells them something (UI thread). The main window implements it with
/// <c>MessageDialog</c>; tests inject a fake.</summary>
public interface IUserPrompt
{
    /// <summary>Shows a message with an OK button; completes when it is dismissed.</summary>
    Task ShowMessageAsync(string title, string message);

    /// <summary>Asks a yes/no question; true when the user accepts.</summary>
    Task<bool> ConfirmAsync(string title, string message);
}
