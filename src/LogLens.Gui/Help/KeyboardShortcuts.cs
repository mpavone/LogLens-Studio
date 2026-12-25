namespace LogLens.Gui.Help;

/// <summary>One line of Help › Keyboard Shortcuts: what it does and its keys.</summary>
public sealed record Shortcut(string Group, string Action, string Keys);

/// <summary>The keyboard shortcuts of LogLens Studio, as the user guide lists them ("Keyboard shortcuts"); a test
/// keeps the two in step. Written with Ctrl: <see cref="ForPlatform"/> shows Cmd on macOS.</summary>
public static class KeyboardShortcuts
{
    public static IReadOnlyList<Shortcut> All { get; } =
    [
        new("Files", "Open files", "Ctrl+O"),
        new("Files", "Open a folder", "Ctrl+Shift+O"),
        new("Files", "Find in files", "Ctrl+Shift+H"),
        new("Files", "Close tab", "Ctrl+W (or middle click on the tab)"),
        new("View", "Follow on/off", "Ctrl+Shift+F"),
        new("View", "Formatted view / CSV grid / YAML view on / off", "Ctrl+Shift+B"),
        new("View", "Format Line", "Ctrl+Shift+J"),
        new("View", "Reformat", "F5"),
        new("View", "Collapse / expand (formatted and YAML views)", "Ctrl+Shift+[ / Ctrl+Shift+] (or Ctrl+Shift+- / Ctrl+Shift++)"),
        new("View", "Collapse to level 1…9 / expand all", "Ctrl+K, then 1…9 / Ctrl+K, then 0"),
        new("Go", "Go to line", "Ctrl+G"),
        new("Go", "Go to column (CSV grid)", "Ctrl+Shift+G"),
        new("Go", "Toggle bookmark", "Ctrl+F2"),
        new("Go", "Next / previous bookmark", "F2 / Shift+F2"),
        new("Go", "Next format error (formatted view, YAML view)", "F8"),
        new("Search", "Find (open the search bar)", "Ctrl+F"),
        new("Search", "Find next / previous", "F3 / Shift+F3 (Enter / Shift+Enter in the bar)"),
        new("Search", "Find all", "Ctrl+Shift+A, Alt+Enter"),
        new("Search", "Close the search bar", "Esc (in the bar)"),
        new("Search", "Cancel search, copy, export, go-to wait", "Esc (in the text)"),
        new("Search", "Open a find-all result", "Enter or double-click (in the panel)"),
        new("Edit", "Select all", "Ctrl+A"),
        new("Edit", "Copy", "Ctrl+C, Ctrl+Insert"),
        new("Edit", "Copy with the column names (CSV grid)", "Ctrl+Shift+C"),
        new("Move", "Move caret", "arrows; Ctrl+Left/Right by word (Alt on macOS); Home/End line start/end"),
        new("Move", "First / last line", "Ctrl+Home / Ctrl+End"),
        new("Move", "Extend selection", "Shift + any caret movement"),
        new("Move", "Scroll a page", "Page Up / Page Down"),
        new("Move", "Scroll sideways", "Shift+mouse wheel"),
        new("Help", "User guide", "F1"),
    ];

    /// <summary>The shortcuts as this platform's keys: on macOS Cmd replaces Ctrl, except Ctrl+Insert, and the
    /// caret moves by word with Alt (the text says so already).</summary>
    public static IReadOnlyList<Shortcut> ForPlatform(bool macOS) => macOS
        ? All.Select(s => s with { Keys = ToMac(s.Keys) }).ToList()
        : All;

    internal static string ToMac(string keys) =>
        keys.Replace("Ctrl+Left/Right", "\u0001", StringComparison.Ordinal)
            .Replace("Ctrl+Insert", "\u0002", StringComparison.Ordinal)
            .Replace("Ctrl+", "Cmd+", StringComparison.Ordinal)
            .Replace("\u0001", "Ctrl+Left/Right", StringComparison.Ordinal)
            .Replace("\u0002", "Ctrl+Insert", StringComparison.Ordinal);
}
