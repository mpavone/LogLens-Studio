using CommunityToolkit.Mvvm.Input;
using LogLens.Core.Formatting;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// Switching between a tab and its formatted view (View › Formatted View, the status bar's format label). The formatted
/// tab takes the source tab's place in <see cref="Tabs"/>; the source tab stays alive meanwhile (follow, search and
/// bookmarks go on) and comes back on the way out. Both ways keep the top line through the copy's exact position
/// map; when the formatter has not reached the line yet, the formatted view scrolls there as soon as the copy has it.
/// Switching off keeps a complete copy for reuse; closing the tab, a restart of the formatting and the app's shutdown
/// delete it.
/// </summary>
public partial class MainWindowViewModel
{
    public const string FormattedViewTitle = "Formatted view";
    public const string WaitForFormattingMessage = "Wait until formatting completes";

    private static bool IsFormattable(FormatDetection? format) =>
        format?.Format is DocumentFormat.Json or DocumentFormat.JsonLines or DocumentFormat.Xml;

    private FormattingLimits FormattingLimits() =>
        new(MaxTempBytes: (long)(Settings.FormattedView.MaxTempGiB * (1L << 30)));

    /// <summary>View › Formatted View (Ctrl+Shift+B, the status bar label): enabled for JSON, JSON Lines and XML.</summary>
    [RelayCommand(CanExecute = nameof(CanToggleFormattedView), AllowConcurrentExecutions = true)]
    private Task ToggleFormattedView() => SelectedTab switch
    {
        { FormattedFrom: not null } formatted => SwitchToSourceAsync(formatted),
        { } tab => SwitchToFormattedAsync(tab),
        _ => Task.CompletedTask,
    };

    private bool CanToggleFormattedView() => IsFormattable(SelectedTab?.Format);

    private async Task SwitchToFormattedAsync(DocumentViewModel source)
    {
        long offset = source.TopLineStartOffset();
        if (TryShowFormatted(source, source, f => f.LineAtSourceOffset(offset)) is { } error)
            await TabPrompt.ShowMessageAsync(FormattedViewTitle, error);
    }

    /// <summary>Starts formatting <paramref name="source"/> and shows its formatted tab in place of
    /// <paramref name="shown"/>, the top line given by <paramref name="top"/>. Returns the message of a refusal (nothing
    /// changed then), or null.</summary>
    private string? TryShowFormatted(DocumentViewModel source, DocumentViewModel shown, Func<DocumentViewModel, Func<long?>> top)
    {
        if (source.Format is not { } format || !IsFormattable(format)) return null;
        FormattingSession session;
        try
        {
            session = FormattingSession.Start(source.Document, format, new FormatOptions(Settings.FormattedView.Indent), FormattingLimits());
        }
        catch (InsufficientSpaceException e)
        {
            return e.Message;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"Cannot format {source.Title}: {e.Message}";
        }
        var formatted = DocumentViewModel.CreateFormatted(source, session);
        formatted.FormattedStateChanged += OnFormattedStateChanged;
        Replace(shown, formatted);
        formatted.ShowAtTopWhenReady(top(formatted));
        return null;
    }

    /// <summary>Shows the source tab of <paramref name="formatted"/> again at the same place and disposes the formatted
    /// tab (a complete copy is kept for reuse, unless <paramref name="keepForReuse"/> is false).</summary>
    private async Task SwitchToSourceAsync(DocumentViewModel formatted, bool keepForReuse = true)
    {
        var source = formatted.FormattedFrom!;
        long line = formatted.TopSourceLine();
        if (!Replace(formatted, source)) return;
        source.ShowLineAtTop(line);
        await DisposeFormattedAsync(formatted, keepForReuse);
    }

    /// <summary>Puts <paramref name="tab"/> at <paramref name="old"/>'s index in <see cref="Tabs"/>, selected when
    /// <paramref name="old"/> was. False when <paramref name="old"/> is no longer a tab.</summary>
    private bool Replace(DocumentViewModel old, DocumentViewModel tab)
    {
        int index = Tabs.IndexOf(old);
        if (index < 0) return false;
        bool selected = ReferenceEquals(SelectedTab, old);
        Tabs[index] = tab;
        if (selected || SelectedTab is null) SelectedTab = tab;
        return true;
    }

    private async Task DisposeFormattedAsync(DocumentViewModel formatted, bool keepForReuse, bool session = true)
    {
        formatted.FormattedStateChanged -= OnFormattedStateChanged;
        await formatted.DisposeAsync();
        if (session && formatted.Session is { } s) await s.DisposeAsync(keepForReuse);
    }

    /// <summary>Disposes a closed tab: a formatted tab with its session (the copy is deleted) and its source tab.</summary>
    private async Task DisposeTabAsync(DocumentViewModel tab)
    {
        if (tab.FormattedFrom is { } source)
        {
            await DisposeFormattedAsync(tab, keepForReuse: false);
            await source.DisposeAsync();
        }
        else await tab.DisposeAsync();
    }

    /// <summary>App shutdown: every formatted tab shows its source again, its formatting stops and its copy is deleted
    /// (the tabs are closed after).</summary>
    public Task CloseFormattedViewsAsync() =>
        Task.WhenAll(Tabs.Where(t => t.Session is not null).ToList().Select(t => SwitchToSourceAsync(t, keepForReuse: false)));

    /// <summary>True while a formatted tab is open (its copy is deleted at shutdown).</summary>
    public bool HasFormattedViews => Tabs.Any(t => t.Session is not null);

    /// <summary>UI thread: the session of <paramref name="sender"/> changed. A JSON Lines restart gave it a new copy: the
    /// tab is rebuilt over it, at the record of the same source line.</summary>
    private void OnFormattedStateChanged(object? sender, EventArgs e)
    {
        if (sender is not DocumentViewModel { Session: { } session, FormattedFrom: { } source } formatted || formatted.IsDisposed)
            return;
        if (!ReferenceEquals(session.Copy, formatted.Document) && Tabs.Contains(formatted))
        {
            long sourceLine = formatted.TopRecordSourceLine();
            var rebuilt = DocumentViewModel.CreateFormatted(source, session);
            rebuilt.FormattedStateChanged += OnFormattedStateChanged;
            Replace(formatted, rebuilt);
            rebuilt.ShowAtTopWhenReady(rebuilt.RecordOfSourceLine(sourceLine));
            _ = DisposeFormattedAsync(formatted, keepForReuse: false, session: false);   // never throws
            return;
        }
        if (ReferenceEquals(formatted, SelectedTab)) NotifyFormatCommands();
    }

    /// <summary>Go › Next Format Error (F8).</summary>
    [RelayCommand(CanExecute = nameof(CanNextFormatError))]
    private Task NextFormatError() => SelectedTab?.NextFormatErrorAsync() ?? Task.CompletedTask;

    private bool CanNextFormatError() => SelectedTab?.Session is not null;

    /// <summary>View › Reformat (F5): formats the source again (it changed, or writing stopped), keeping the place.</summary>
    [RelayCommand(CanExecute = nameof(CanReformat))]
    private async Task Reformat()
    {
        if (SelectedTab is not { FormattedFrom: { } source } formatted) return;
        if (!IsFormattable(source.Format))
        {
            await SwitchToSourceAsync(formatted);   // reloaded as another format
            return;
        }
        long offset = formatted.TopSourceOffset();
        if (TryShowFormatted(source, formatted, f => f.LineAtSourceOffset(offset)) is { } error)
        {
            await TabPrompt.ShowMessageAsync(FormattedViewTitle, error);
            return;
        }
        await DisposeFormattedAsync(formatted, keepForReuse: false);
    }

    private bool CanReformat() =>
        SelectedTab?.Session is { } s && (s.IsStale || s.StopReason is not null || s.Completion.IsFaulted);

    /// <summary>File › Save Formatted As…: copies the complete formatted copy to a file the user picks.</summary>
    [RelayCommand(CanExecute = nameof(CanSaveFormattedAs))]
    private async Task SaveFormattedAs()
    {
        if (SelectedTab is not { Session: { } session } tab || Dialogs is not { } dialogs) return;
        if (!session.IsComplete)
        {
            await TabPrompt.ShowMessageAsync(FormattedViewTitle, WaitForFormattingMessage);
            return;
        }
        string name = $"{Path.GetFileNameWithoutExtension(tab.Path)}.formatted{Path.GetExtension(tab.Path)}";
        string? target;
        try
        {
            target = await dialogs.PickExportTargetAsync(name, Path.GetDirectoryName(tab.Path));
        }
        catch (Exception ex)
        {
            await ReportDialogFailureAsync($"Cannot show the save dialog: {ex.Message}");
            return;
        }
        if (target is null) return;
        string copy = tab.Document.Path;
        try
        {
            await Task.Run(() => CopyShared(copy, target));
            StatusMessage = $"Saved {target}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await TabPrompt.ShowMessageAsync(FormattedViewTitle, $"Cannot save {target}: {ex.Message}");
        }
    }

    private bool CanSaveFormattedAs() => SelectedTab?.Session is { IsComplete: true };

    /// <summary>Copies a file another handle may still write (a JSON Lines copy keeps growing).</summary>
    private static void CopyShared(string from, string to)
    {
        using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        using var output = new FileStream(to, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        input.CopyTo(output);
    }
}
