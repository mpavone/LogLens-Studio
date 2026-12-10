namespace MLogPad.Gui.Settings;

public static class ConfigDirectory
{
    /// <summary>Per-user config dir: %APPDATA%\MLogPad, $XDG_CONFIG_HOME/mlogpad or ~/.config/mlogpad, ~/Library/Application Support/MLogPad.</summary>
    public static string Resolve()
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MLogPad");

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS())
            return Path.Combine(home, "Library", "Application Support", "MLogPad");

        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        return Path.Combine(string.IsNullOrEmpty(xdg) ? Path.Combine(home, ".config") : xdg, "mlogpad");
    }
}
