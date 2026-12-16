using Terminal.Gui.Drawing;
using Terminal.Gui.ViewBase;

namespace LogLens.Cli.Tui;

/// <summary>The key table (<c>h</c> / <c>F1</c>), full screen; any key closes it (handled by the window).</summary>
internal sealed class HelpView : View
{
    private static readonly string[] s_lines =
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
        "  Ctrl+C             stop a search or close a prompt",
        "  Mouse wheel        scroll 3 lines",
        "  q  Esc             quit (close the list)",
        "  h  F1              this help",
        "",
        "Press any key to close.",
    ];

    public HelpView() => Visible = false;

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
            if (y < s_lines.Length) AddStr(0, y, s_lines[y].Length > width ? s_lines[y][..width] : s_lines[y]);
        }
        return true;
    }
}
