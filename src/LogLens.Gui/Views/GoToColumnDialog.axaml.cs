using Avalonia.Controls;

namespace LogLens.Gui.Views;

/// <summary>Asks a column of the CSV grid (Go › Go to Column…): a header name or a column letter. Closes with the text
/// typed, or null when cancelled.</summary>
public partial class GoToColumnDialog : Window
{
    public GoToColumnDialog()
    {
        InitializeComponent();
        OkButton.Click += (_, _) => Accept();
        CancelButton.Click += (_, _) => Close(null);
        Opened += (_, _) => ColumnBox.Focus();
    }

    private void Accept()
    {
        if (!string.IsNullOrWhiteSpace(ColumnBox.Text))
        {
            Close(ColumnBox.Text);
            return;
        }
        ErrorText.IsVisible = true;
        ColumnBox.Focus();
    }

    /// <summary>Types <paramref name="text"/> and presses Go (tests).</summary>
    internal void Answer(string text)
    {
        ColumnBox.Text = text;
        Accept();
    }
}
