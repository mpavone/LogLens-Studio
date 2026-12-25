using Avalonia.Controls;
using Avalonia.Platform.Storage;
using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Views;

/// <summary><see cref="IAppDialogs"/> shown over <paramref name="owner"/>: the platform's open-file picker (several
/// files) and save picker (export), <see cref="GoToLineDialog"/>, <see cref="GoToColumnDialog"/> and
/// <see cref="FontDialog"/>.</summary>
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

    public Task<string?> AskColumnAsync() => new GoToColumnDialog().ShowDialog<string?>(owner);

    public async Task<string?> PickExportTargetAsync(string suggestedName, string? folder)
    {
        var storage = owner.StorageProvider;
        if (!storage.CanSave) return null;
        var options = new FilePickerSaveOptions
        {
            Title = "Export",
            SuggestedFileName = suggestedName,
            DefaultExtension = "log",
            ShowOverwritePrompt = true,
        };
        if (folder is not null) options.SuggestedStartLocation = await storage.TryGetFolderFromPathAsync(folder);
        var file = await storage.SaveFilePickerAsync(options);
        return file?.TryGetLocalPath();   // only a local file can be written
    }

    public async Task<string?> PickFolderAsync(string title)
    {
        var storage = owner.StorageProvider;
        if (!storage.CanPickFolder) return null;
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return folders.Count == 0 ? null : folders[0].TryGetLocalPath();   // only a local folder can be listed
    }

    public Task<FontChoice?> AskFontAsync(FontChoice current) => new FontDialog(current).ShowDialog<FontChoice?>(owner);

    public Task ShowAboutAsync() => new AboutDialog().ShowDialog(owner);

    private ShortcutsDialog? _shortcuts;

    /// <summary>Not modal, so it can stay open beside the text while working; owned by the main window, so it closes
    /// with it. Asked again while open, it is brought to the front instead of opening a second one.</summary>
    public Task ShowShortcutsAsync()
    {
        if (_shortcuts is { } open)
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return Task.CompletedTask;
        }
        var window = new ShortcutsDialog();
        window.Closed += (_, _) => { if (ReferenceEquals(_shortcuts, window)) _shortcuts = null; };
        _shortcuts = window;
        window.Show(owner);
        return Task.CompletedTask;
    }

    /// <summary>The open Keyboard Shortcuts window, if any (tests).</summary>
    internal ShortcutsDialog? ShortcutsWindow => _shortcuts;

    public Task<bool> OpenUrlAsync(string url) => LaunchAsync(owner, url);

    /// <summary>Opens <paramref name="url"/> with the platform's launcher (the browser); false when it could not.</summary>
    internal static async Task<bool> LaunchAsync(TopLevel from, string url)
    {
        try
        {
            return await from.Launcher.LaunchUriAsync(new Uri(url));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;   // no browser, no launcher: reported by the caller
        }
    }
}
