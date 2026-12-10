using System.Text.Json;

namespace MLogPad.Gui.Settings;

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _directory;

    public SettingsStore(string directory) => _directory = directory;

    private string FilePath => Path.Combine(_directory, "settings.json");

    /// <summary>Missing file gives defaults without a warning; unreadable or invalid content gives defaults and a warning.</summary>
    public (AppSettings Settings, string? Warning) Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return (new AppSettings(), null);
            var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options);
            return s is null
                ? (new AppSettings(), "Settings file is empty; using defaults.")
                : (s, null);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return (new AppSettings(), $"Could not read settings ({e.Message}); using defaults.");
        }
    }

    /// <summary>Atomic: writes a temp file in the same directory, then moves it over settings.json.</summary>
    public void Save(AppSettings s)
    {
        Directory.CreateDirectory(_directory);
        var temp = Path.Combine(_directory, $"settings.json.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(s, Options));
            File.Move(temp, FilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
