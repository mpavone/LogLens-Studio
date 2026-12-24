using LogLens.Gui.Settings;

namespace LogLens.Gui.ViewModels;

/// <summary>The bookmarks of the plain view of each file, kept in the settings for the next start (those of the recent
/// files only). A formatted view's bookmarks are lines of its copy: they are not kept. The file is read off the UI
/// thread (its length and a hash of its start), so that bookmarks are given back only to the same file, or to that file
/// grown at the end.</summary>
public partial class MainWindowViewModel
{
    private Task _bookmarkWork = Task.CompletedTask;

    /// <summary>Completes when the last bookmark restore or save started so far has reached the settings (tests).</summary>
    internal Task BookmarksSettled => _bookmarkWork;

    /// <summary>A newly opened plain tab of <paramref name="full"/>: its saved bookmarks are given back, and its changes
    /// are saved.</summary>
    private void TrackBookmarks(DocumentViewModel tab, string full)
    {
        if (tab.FormattedFrom is not null) return;
        if (FindSavedBookmarks(full) is { } saved) _bookmarkWork = RestoreBookmarksAsync(tab, full, saved);
        tab.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DocumentViewModel.Bookmarks) && !tab.IsDisposed)
                _bookmarkWork = SaveBookmarksAsync(tab, full);
        };
    }

    private SavedBookmarks? FindSavedBookmarks(string full) =>
        Settings.Bookmarks.FirstOrDefault(kv => RecentFileList.PathComparer.Equals(kv.Key, full)).Value;

    private async Task RestoreBookmarksAsync(DocumentViewModel tab, string full, SavedBookmarks saved)
    {
        bool matches = await Task.Run(() => saved.Matches(full));
        if (!matches)
        {
            SetSavedBookmarks(full, null);   // another file now: its line numbers mean nothing
            return;
        }
        tab.RestoreBookmarks(saved.Lines);   // saved again by the change it makes (unchanged)
    }

    private async Task SaveBookmarksAsync(DocumentViewModel tab, string full)
    {
        var lines = tab.Bookmarks.ToList();
        var saved = lines.Count == 0 ? null : await Task.Run(() => SavedBookmarks.Capture(full, lines));
        if (lines.Count > 0 && saved is null) return;   // unreadable now: the last saved ones stay
        SetSavedBookmarks(full, saved);
    }

    /// <summary>UI thread: sets (null: removes) the saved bookmarks of <paramref name="full"/>.</summary>
    private void SetSavedBookmarks(string full, SavedBookmarks? saved)
    {
        var bookmarks = Settings.Bookmarks
            .Where(kv => !RecentFileList.PathComparer.Equals(kv.Key, full))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        if (saved is not null) bookmarks[full] = saved;
        else if (bookmarks.Count == Settings.Bookmarks.Count) return;   // nothing saved for it
        if (saved is not null && FindSavedBookmarks(full) is { } old && old.Head == saved.Head
            && old.Length == saved.Length && old.Lines.SequenceEqual(saved.Lines)) return;
        UpdateSettings(Settings with { Bookmarks = bookmarks });
    }

    /// <summary>Keeps the bookmarks of the recent files only.</summary>
    private AppSettings PruneBookmarks(AppSettings settings)
    {
        if (settings.Bookmarks is not { Count: > 0 } all) return settings;
        var kept = all.Where(kv => RecentFiles.Any(r => RecentFileList.PathComparer.Equals(r, kv.Key))).ToList();
        return kept.Count == all.Count ? settings : settings with { Bookmarks = kept.ToDictionary(kv => kv.Key, kv => kv.Value) };
    }
}
