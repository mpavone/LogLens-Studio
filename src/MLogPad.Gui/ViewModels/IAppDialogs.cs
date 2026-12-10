namespace MLogPad.Gui.ViewModels;

/// <summary>A font family (null = the default monospace list) and size.</summary>
public sealed record FontChoice(string? Family, double Size);

/// <summary>The main window's dialogs (UI thread). The window implements them; tests inject a fake.</summary>
public interface IAppDialogs
{
    Task<IReadOnlyList<string>> PickFilesToOpenAsync();
    Task<long?> AskLineNumberAsync(long knownLines, bool indexing);
    Task<FontChoice?> AskFontAsync(FontChoice current);
}
