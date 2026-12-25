namespace LogLens.Gui.ViewModels;

/// <summary>A font family (null = the default monospace list) and size.</summary>
public sealed record FontChoice(string? Family, double Size);

/// <summary>The main window's dialogs (UI thread). The window implements them; tests inject a fake.</summary>
public interface IAppDialogs
{
    Task<IReadOnlyList<string>> PickFilesToOpenAsync();
    Task<long?> AskLineNumberAsync(long knownLines, bool indexing);

    /// <summary>Asks a column of the CSV grid: a header name or a column letter (Go › Go to Column…); null when
    /// cancelled.</summary>
    Task<string?> AskColumnAsync();
    Task<FontChoice?> AskFontAsync(FontChoice current);

    /// <summary>Asks for a folder (the platform's folder picker): a local path, or null when cancelled.</summary>
    Task<string?> PickFolderAsync(string title);

    /// <summary>Asks where to export (the platform's save picker, which confirms overwriting): a local path, or null
    /// when cancelled. <paramref name="folder"/> is where the picker starts (null = its default).</summary>
    Task<string?> PickExportTargetAsync(string suggestedName, string? folder);

    /// <summary>Help › About LogLens Studio.</summary>
    Task ShowAboutAsync();

    /// <summary>Help › Keyboard Shortcuts: a window beside the main one (not modal), closed with it.</summary>
    Task ShowShortcutsAsync();

    /// <summary>Opens a web page in the user's browser; false when the platform could not.</summary>
    Task<bool> OpenUrlAsync(string url);
}
