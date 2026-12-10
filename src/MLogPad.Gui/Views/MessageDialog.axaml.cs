using Avalonia.Controls;

namespace MLogPad.Gui.Views;

/// <summary>A modal message with an OK button (open errors and other reports).</summary>
public partial class MessageDialog : Window
{
    public MessageDialog()
    {
        InitializeComponent();
        OkButton.Click += (_, _) => Close();
    }

    public MessageDialog(string title, string message) : this()
    {
        Title = title;
        Message = message;
    }

    public string Message
    {
        get => MessageText.Text ?? "";
        init => MessageText.Text = value;
    }

    /// <summary>Shows the message modally over <paramref name="owner"/>, once the owner is visible.</summary>
    public static async Task ShowAsync(Window owner, string title, string message)
    {
        if (!owner.IsVisible)
        {
            var opened = new TaskCompletionSource();
            void OnOpened(object? sender, EventArgs e) => opened.TrySetResult();
            owner.Opened += OnOpened;
            try { await opened.Task; }
            finally { owner.Opened -= OnOpened; }
        }
        await new MessageDialog(title, message).ShowDialog(owner);
    }
}
