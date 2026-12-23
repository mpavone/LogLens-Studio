using Terminal.Gui.Drawing;
using Terminal.Gui.ViewBase;

namespace LogLens.Cli.Tui;

/// <summary>The key table (<c>h</c> / <c>F1</c>), full screen; any key closes it (handled by the window).</summary>
internal sealed class HelpView : View
{
    private static readonly string[] s_keys =
    [
        "LogLens viewer - Keys",
        "",
        "  j  Down  Enter     line down            k  Up         line up",
        "  f  PgDn  Space     page down            b  PgUp       page up",
        "  d  / u             half page down / up",
        "  g  Home            start                G  End        end of file",
        "  N g  :             go to line N",
        "  Left  Right        scroll sideways",
        "  /  ?               search forward / backward  (Ctrl+R regex, Ctrl+E case, Ctrl+W word)",
        "  n  N               next / previous match",
        "  &                  filter: show only matching lines (empty: leave the filter)",
        "  L                  Find all: list of the matching lines (Enter goes to a line)",
        "  F                  follow the end of the file (any key stops)",
        "  #                  line numbers on / off",
        FormattedKeysMarker,
        "  Ctrl+C             stop a search or close a prompt",
        "  Mouse wheel        scroll 3 lines",
        "  q  Esc             quit (close the list)",
        "  h  F1              this help",
        "",
        "Press any key to close.",
    ];

    private const string FormattedKeysMarker = "\0";

    /// <summary>The keys of the formatted view, listed only when the feature is on.</summary>
    private static readonly string[] s_formattedKeys =
    [
        "  P                  formatted view on/off: JSON/JSONL/XML/YAML; CSV/TSV columns",
        "  J                  format line: JSON / XML of the top (or match) line",
        "  E                  next format error",
        "  r                  reformat (after the source changed)",
        "  -  +        Collapse / expand the node at the top (formatted view)",
        "  z 1-9  z 0  Collapse to level / expand all",
    ];

    private readonly string[] _lines;

    /// <param name="formattedView">The formatted view is on (settings): its keys are listed.</param>
    public HelpView(bool formattedView = true)
    {
        Visible = false;
        var lines = new List<string>(s_keys.Length + s_formattedKeys.Length);
        foreach (var line in s_keys)
        {
            if (line != FormattedKeysMarker) lines.Add(line);
            else if (formattedView) lines.AddRange(s_formattedKeys);
        }
        _lines = [.. lines];
    }

    public bool IsOpen => Visible;

    public void Open()
    {
        Visible = true;
        SetNeedsDraw();
    }

    public void Close()
    {
        Visible = false;
        SetNeedsDraw();
    }

    protected override bool OnDrawingContent(DrawContext? context)
    {
        int width = Viewport.Width, height = Viewport.Height;
        SetAttribute(GetAttributeForRole(VisualRole.Normal));
        for (int y = 0; y < height; y++)
        {
            AddStr(0, y, new string(' ', width));
            if (y < _lines.Length) AddStr(0, y, _lines[y].Length > width ? _lines[y][..width] : _lines[y]);
        }
        return true;
    }
}
