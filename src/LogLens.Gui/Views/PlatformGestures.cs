using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.LogicalTree;

namespace LogLens.Gui.Views;

/// <summary>
/// Shortcuts are written with Ctrl (Windows, Linux); on macOS the command key is Cmd. <see cref="Apply"/> rewrites the
/// window's key bindings and menu gestures with the platform's command modifier
/// (<see cref="Avalonia.Input.Platform.PlatformHotkeyConfiguration.CommandModifiers"/>).
/// </summary>
internal static class PlatformGestures
{
    /// <summary>The platform's command modifier (Ctrl, or Meta = Cmd on macOS).</summary>
    public static KeyModifiers CommandModifiers =>
        Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;

    /// <summary><paramref name="gesture"/> with Ctrl replaced by <paramref name="command"/>.</summary>
    public static KeyGesture Remap(KeyGesture gesture, KeyModifiers command)
    {
        ArgumentNullException.ThrowIfNull(gesture);
        if (command == KeyModifiers.Control || !gesture.KeyModifiers.HasFlag(KeyModifiers.Control)) return gesture;
        return new KeyGesture(gesture.Key, (gesture.KeyModifiers & ~KeyModifiers.Control) | command);
    }

    /// <summary>Remaps every key binding of <paramref name="window"/> and every menu item gesture in it.</summary>
    public static void Apply(Window window, KeyModifiers command)
    {
        ArgumentNullException.ThrowIfNull(window);
        foreach (var binding in window.KeyBindings)
            if (binding.Gesture is { } g) binding.Gesture = Remap(g, command);
        foreach (var item in window.GetLogicalDescendants().OfType<MenuItem>())
            if (item.InputGesture is { } g) item.InputGesture = Remap(g, command);
    }
}
