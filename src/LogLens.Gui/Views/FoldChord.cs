using Avalonia.Input;

namespace LogLens.Gui.Views;

/// <summary>
/// The two-key gesture of View › Fold › Collapse to Level: the command key with K (Ctrl+K; Cmd+K on macOS), then a
/// digit 0–9 (the main row or the keypad, with or without the command key still held). Any other key after Ctrl+K
/// cancels the chord and does its own work. Avalonia's key gestures have one key, so the window feeds its key presses
/// here (a tunnelling handler, before the focused control).
/// </summary>
internal sealed class FoldChord
{
    private bool _pending;

    /// <summary>Ctrl+K was pressed and the digit is awaited.</summary>
    public bool IsPending => _pending;

    /// <summary>Handles one key press; true when the chord took it (the caller marks the event handled).</summary>
    /// <param name="key">The key pressed.</param>
    /// <param name="modifiers">The modifiers held.</param>
    /// <param name="command">The platform's command modifier (Ctrl, or Meta on macOS).</param>
    /// <param name="canFold">The selected tab can fold now; without it Ctrl+K is not taken.</param>
    /// <param name="collapseToLevel">Runs the digit's Collapse to Level.</param>
    public bool OnKeyDown(Key key, KeyModifiers modifiers, KeyModifiers command, bool canFold, Action<int> collapseToLevel)
    {
        ArgumentNullException.ThrowIfNull(collapseToLevel);
        if (_pending)
        {
            if (IsModifier(key)) return false;   // e.g. Ctrl released and pressed again
            _pending = false;
            if (DigitOf(key) is not int digit || (modifiers != KeyModifiers.None && modifiers != command) || !canFold)
                return false;   // cancelled: the key does its own work
            collapseToLevel(digit);
            return true;
        }
        if (key != Key.K || modifiers != command || !canFold) return false;
        _pending = true;
        return true;
    }

    /// <summary>Forgets a pending Ctrl+K (the window lost the focus).</summary>
    public void Cancel() => _pending = false;

    private static int? DigitOf(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => key - Key.D0,
        >= Key.NumPad0 and <= Key.NumPad9 => key - Key.NumPad0,
        _ => null,
    };

    private static bool IsModifier(Key key) => key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
        or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin;
}
