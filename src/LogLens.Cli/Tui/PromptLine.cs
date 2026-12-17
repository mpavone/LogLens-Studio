using System.Globalization;
using System.Text;
using Terminal.Gui.Drawing;
using Terminal.Gui.Drivers;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;

namespace LogLens.Cli.Tui;

internal enum PromptKind
{
    GoToLine,       // :
    SearchForward,  // /
    SearchBackward, // ?
    Filter,         // &
}

internal enum PromptResult
{
    Editing,
    Submitted,
    Cancelled,
}

/// <summary>
/// The one-line prompt over the status line (<c>:</c>, <c>/</c>, <c>?</c>, <c>&amp;</c>): text editing at the end,
/// Enter submits, Esc / Ctrl+C (or Backspace on empty text) cancels. In search prompts <c>Ctrl+R</c> toggles regex,
/// <c>Ctrl+E</c> exact case (off: smart case), <c>Ctrl+W</c> whole word; the active flags are shown as
/// <c>[regex] [case] [word]</c> and stay for the next prompt. The go-to prompt takes digits only.
/// </summary>
internal sealed class PromptLine : View
{
    private readonly StringBuilder _text = new();
    private readonly List<CellText.Glyph> _glyphs = [];

    public PromptLine() => Visible = false;

    public PromptKind Kind { get; private set; }

    public bool IsOpen => Visible;

    public string Input => _text.ToString();

    public SearchOptions Options { get; private set; } = new();

    public void Open(PromptKind kind)
    {
        Kind = kind;
        _text.Clear();
        Visible = true;
        SetNeedsDraw();
    }

    public void Close()
    {
        Visible = false;
        SetNeedsDraw();
    }

    /// <summary>Applies a key while open; every key is consumed. Submitting or cancelling closes the prompt.</summary>
    public PromptResult HandleKey(Key key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var result = Edit(key);
        if (result != PromptResult.Editing) Close();
        else SetNeedsDraw();
        return result;
    }

    private PromptResult Edit(Key key)
    {
        if (key == Key.Enter) return PromptResult.Submitted;
        if (key == Key.Esc || key == Key.C.WithCtrl) return PromptResult.Cancelled;
        if (key == Key.Backspace)
        {
            if (_text.Length == 0) return PromptResult.Cancelled;
            string text = _text.ToString();
            var elements = StringInfo.ParseCombiningCharacters(text);
            _text.Length = elements[^1];
            return PromptResult.Editing;
        }
        if (Kind != PromptKind.GoToLine)
        {
            if (key == Key.R.WithCtrl) Options = Options with { Regex = !Options.Regex };
            else if (key == Key.E.WithCtrl) Options = Options with { MatchCase = Options.MatchCase is true ? null : true };
            else if (key == Key.W.WithCtrl) Options = Options with { WholeWord = !Options.WholeWord };
        }
        if (key.IsCtrl || key.IsAlt) return PromptResult.Editing;
        var rune = key.AsRune;
        // Shift is part of a printable key (an upper-case letter arrives with ShiftMask); Ctrl/Alt were handled above.
        bool printable = rune.Value >= 0x20 && rune.Value != 0x7F && (key.KeyCode & ~KeyCode.ShiftMask & KeyCode.SpecialMask) == 0;
        if (printable && (Kind != PromptKind.GoToLine || Rune.IsDigit(rune))) _text.Append(rune.ToString());
        return PromptResult.Editing;
    }

    protected override bool OnDrawingContent(DrawContext? context)
    {
        SetAttribute(GetAttributeForRole(VisualRole.Normal));
        int width = Viewport.Width;
        AddStr(0, 0, new string(' ', Math.Max(0, width)));
        string prefix = Kind switch
        {
            PromptKind.GoToLine => ":",
            PromptKind.SearchForward => "/",
            PromptKind.SearchBackward => "?",
            _ => "&",
        };
        string flags = Kind == PromptKind.GoToLine ? "" : Flags(Options);
        string line = prefix + _text + (flags.Length > 0 ? "  " + flags : "");
        int left = Math.Max(0, CellText.ColumnOf(line, line.Length) - width + 1);   // keep the end in view
        CellText.Layout(line, left, width, _glyphs);
        foreach (var g in _glyphs) AddStr(g.Column, 0, g.Text);
        return true;
    }

    private static string Flags(SearchOptions o) => string.Join(" ",
        new[] { o.Regex ? "[regex]" : null, o.MatchCase is true ? "[case]" : null, o.WholeWord ? "[word]" : null }
            .Where(f => f is not null));
}
