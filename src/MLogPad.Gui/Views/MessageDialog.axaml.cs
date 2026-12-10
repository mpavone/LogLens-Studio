using Avalonia.Controls;

namespace MLogPad.Gui.Views;

/// <summary>A modal message with an OK button (open errors and other reports), or a Yes/No question.</summary>
public partial class MessageDialog : Window
{
    public MessageDialog()
    {
        InitializeComponent();
        OkButton.Click += (_, _) => Close(true);
        CancelButton.Click += (_, _) => Close(false);
    }

    public MessageDialog(string title, string message, bool question = false) : this()
    {
        Title = title;
        Message = message;
        if (!question) return;
        OkButton.Content = "Yes";
        OkButton.IsCancel = false;
        CancelButton.IsVisible = true;
        CancelButton.IsCancel = true;
    }

    public string Message
    {
        get => MessageText.Text ?? "";
        init => MessageText.Text = value;
    }

    /// <summary>Shows the message modally over <paramref name="owner"/>, once the owner is visible.</summary>
    public static async Task ShowAsync(Window owner, string title, string message)
    {
        await WhenVisibleAsync(owner);
        await new MessageDialog(title, message).ShowDialog(owner);
    }

    /// <summary>Asks a Yes/No question modally over <paramref name="owner"/>; true for Yes (closing the window is No).</summary>
    public static async Task<bool> ConfirmAsync(Window owner, string title, string message)
    {
        await WhenVisibleAsync(owner);
        return await new MessageDialog(title, message, question: true).ShowDialog<bool?>(owner) == true;
    }

    /// <summary>Clicks Yes (OK) or No; for tests and keyboard-less automation.</summary>
    internal void Answer(bool yes) => Close(yes);

    private static async Task WhenVisibleAsync(Window owner)
    {
        if (owner.IsVisible) return;
        var opened = new TaskCompletionSource();
        void OnOpened(object? sender, EventArgs e) => opened.TrySetResult();
        owner.Opened += OnOpened;
        try { await opened.Task; }
        finally { owner.Opened -= OnOpened; }
    }
}
