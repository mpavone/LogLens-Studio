namespace LogLens.Core.Settings;

public static class ConfigDirectory
{
    /// <summary>Per-user config dir: %APPDATA%\LogLens, $XDG_CONFIG_HOME/loglens or ~/.config/loglens, ~/Library/Application Support/LogLens.</summary>
    public static string Resolve() => Resolve(AppName, LinuxName);

    /// <summary>
    /// The config dir, migrated first: when it does not exist yet and the pre-rename MLogPad dir does, the old
    /// dir's contents (settings.json: recent files, font, ...) are copied into it. The old dir is never deleted.
    /// A failed copy is not fatal: the app starts with defaults.
    /// </summary>
    public static string ResolveAndMigrate()
    {
        var dir = Resolve();
        MigrateFrom(Resolve(LegacyAppName, LegacyLinuxName), dir);
        return dir;
    }

    private const string AppName = "LogLens";
    private const string LinuxName = "loglens";
    // The product was called MLogPad before the rename (2026-12-11); its settings folder is migrated once.
    private const string LegacyAppName = "MLogPad";
    private const string LegacyLinuxName = "mlogpad";

    private static string Resolve(string appName, string linuxName)
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), appName);

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS())
            return Path.Combine(home, "Library", "Application Support", appName);

        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        return Path.Combine(string.IsNullOrEmpty(xdg) ? Path.Combine(home, ".config") : xdg, linuxName);
    }

    /// <summary>Copies <paramref name="legacyDir"/> into <paramref name="newDir"/> when only the legacy dir exists. Returns true when it copied.</summary>
    internal static bool MigrateFrom(string legacyDir, string newDir)
    {
        if (Directory.Exists(newDir) || !Directory.Exists(legacyDir)) return false;
        // Copy into a sibling temp dir, then rename: a half-finished copy never looks like a migrated dir.
        var temp = newDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + ".migrating-" + Guid.NewGuid().ToString("N");
        try
        {
            CopyTree(legacyDir, temp);
            Directory.Move(temp, newDir);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch (Exception c) when (c is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var sub in Directory.GetDirectories(from))
            CopyTree(sub, Path.Combine(to, Path.GetFileName(sub)));
    }
}
