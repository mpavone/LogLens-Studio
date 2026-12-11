using System.Globalization;
using Avalonia.Controls;

namespace LogLens.Gui.Views;

/// <summary>Asks a 1-based line number (Go › Go to Line…). Closes with the number, or null when cancelled.</summary>
public partial class GoToLineDialog : Window
{
    public GoToLineDialog()
    {
        InitializeComponent();
        OkButton.Click += (_, _) => Accept();
        CancelButton.Click += (_, _) => Close(null);
        Opened += (_, _) => LineBox.Focus();
    }

    /// <param name="knownLines">Lines indexed so far.</param>
    /// <param name="indexing">Indexing still runs: lines past <paramref name="knownLines"/> are waited for.</param>
    public GoToLineDialog(long knownLines, bool indexing) : this()
    {
        string count = knownLines.ToString("N0", CultureInfo.InvariantCulture);
        PromptText.Text = indexing
            ? $"Line number (1 – {count} so far, indexing):"
            : $"Line number (1 – {count}):";
    }

    /// <summary>The number typed: digits, optionally with spaces or the separators , . ' _ ; null when not a number.
    /// Values too large for a <see cref="long"/> become <see cref="long.MaxValue"/> (the go-to clamps).</summary>
    public static long? Parse(string? text)
    {
        if (text is null) return null;
        var digits = new string(text.Where(c => !char.IsWhiteSpace(c) && c is not (',' or '.' or '\'' or '_')).ToArray());
        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit)) return null;
        return long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out long n) ? n : long.MaxValue;
    }

    private void Accept()
    {
        if (Parse(LineBox.Text) is { } line)
        {
            Close(line);
            return;
        }
        ErrorText.IsVisible = true;
        LineBox.Focus();
    }

    /// <summary>Types <paramref name="text"/> and presses Go (tests).</summary>
    internal void Answer(string text)
    {
        LineBox.Text = text;
        Accept();
    }
}
