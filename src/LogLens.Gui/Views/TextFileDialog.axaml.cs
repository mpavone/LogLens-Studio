using Avalonia.Controls;

namespace LogLens.Gui.Views;

/// <summary>A read-only text, such as the license, in a resizable window.</summary>
public partial class TextFileDialog : Window
{
    public TextFileDialog()
    {
        InitializeComponent();
        CloseButton.Click += (_, _) => Close();
    }

    public TextFileDialog(string title, string text) : this()
    {
        Title = title;
        Body.Text = text;
    }

    internal string Text => Body.Text ?? "";
}
