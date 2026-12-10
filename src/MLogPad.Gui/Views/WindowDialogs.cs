using Avalonia.Controls;
using Avalonia.Platform.Storage;
using MLogPad.Gui.ViewModels;

namespace MLogPad.Gui.Views;

/// <summary><see cref="IAppDialogs"/> shown over <paramref name="owner"/>: the platform's open-file picker (several
/// files), <see cref="GoToLineDialog"/> and <see cref="FontDialog"/>.</summary>
internal sealed class WindowDialogs(Window owner) : IAppDialogs
{
    public async Task<IReadOnlyList<string>> PickFilesToOpenAsync()
    {
        var storage = owner.StorageProvider;
        if (!storage.CanOpen) return [];
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Open", AllowMultiple = true });
        // Only local files can be read (the picker may offer others on some platforms).
        return files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
    }

    public Task<long?> AskLineNumberAsync(long knownLines, bool indexing) =>
        new GoToLineDialog(knownLines, indexing).ShowDialog<long?>(owner);

    public Task<FontChoice?> AskFontAsync(FontChoice current) => new FontDialog(current).ShowDialog<FontChoice?>(owner);
}
