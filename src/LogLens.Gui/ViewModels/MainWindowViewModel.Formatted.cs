using CommunityToolkit.Mvvm.Input;
using LogLens.Core.Formatting;
using LogLens.Gui.Settings;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// Switching between a tab and its formatted view (View › Formatted View, the status bar's format label). The formatted
/// tab takes the source tab's place in <see cref="Tabs"/>; the source tab stays alive meanwhile (follow, search and
/// bookmarks go on) and comes back on the way out. Both ways keep the top line through the copy's exact position
/// map; when the formatter has not reached the line yet, the formatted view scrolls there as soon as the copy has it.
/// Switching off keeps a complete copy for reuse within the open tab; closing the tab, switching the feature off, a
/// restart of the formatting and the app's shutdown delete it.
/// </summary>
public partial class MainWindowViewModel
{
    public const string FormattedViewTitle = "Formatted view";
    public const string WaitForFormattingMessage = "Wait until formatting completes";

    private static bool IsFormattable(FormatDetection? format) =>
        format?.Format is DocumentFormat.Json or DocumentFormat.JsonLines or DocumentFormat.Xml;

    private FormattingLimits FormattingLimits() =>
        new(MaxTempBytes: (long)(Settings.FormattedView.MaxTempGiB * (1L << 30)));

    /// <summary>View › Formatted View (Ctrl+Shift+B, the status bar label): enabled for JSON, JSON Lines and XML (a
    /// formatted tab), CSV and TSV (the same tab's grid mode), YAML (the same tab's colours and validation marks).</summary>
    [RelayCommand(CanExecute = nameof(CanToggleFormattedView), AllowConcurrentExecutions = true)]
    private Task ToggleFormattedView() => SelectedTab switch
    {
        { FormattedFrom: not null } formatted => SwitchToSourceAsync(formatted),
        { IsGridView: true } grid => grid.ShowTextAsync(),
        { IsYamlView: true } yaml => CloseYaml(yaml),
        { Format.Format: DocumentFormat.Yaml } yaml => yaml.ShowYamlViewAsync(),
        { } csv when DocumentViewModel.IsCsv(csv.Format) => csv.ShowGridAsync(),
        { } tab => SwitchToFormattedAsync(tab),
        _ => Task.CompletedTask,
    };

    private bool CanToggleFormattedView() =>
        IsFormattable(SelectedTab?.Format) || DocumentViewModel.IsCsv(SelectedTab?.Format) || SelectedTab?.Format?.Format is DocumentFormat.Yaml;

    private static Task CloseYaml(DocumentViewModel tab)
    {
        tab.CloseYamlView();
        return Task.CompletedTask;
    }

    /// <summary>The formatted view keeps the top line: JSON and XML at its first token (an indented line's leading
    /// blanks belong to no formatted line), read on the thread pool.</summary>
    private async Task SwitchToFormattedAsync(DocumentViewModel source)
    {
        long line = source.TopLine;
        long offset = 0;
        if (source.Format?.Format is not DocumentFormat.JsonLines && IsFormattable(source.Format))
        {
            var document = source.Document;
            try
            {
                offset = await Task.Run(() => DocumentViewModel.FirstTokenOffset(document, line));
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or UnauthorizedAccessException)
            {
                // Unreadable now: the top of the copy.
            }
        }
        if (TryShowFormatted(source, source, TopAt(source, offset, line)) is { } error)
            await TabPrompt.ShowMessageAsync(FormattedViewTitle, error);
    }

    /// <summary>Where a new formatted tab of <paramref name="source"/> puts its top: JSON Lines at the record of
    /// <paramref name="sourceLine"/> (the in-memory record map, exact), JSON and XML at the line of
    /// <paramref name="sourceOffset"/> (the offsets file, exact once written).</summary>
    private static Func<DocumentViewModel, Func<long?>> TopAt(DocumentViewModel source, long sourceOffset, long sourceLine) =>
        source.Format?.Format is DocumentFormat.JsonLines
            ? f => f.RecordOfSourceLine(sourceLine)
            : f => f.LineAtSourceOffset(sourceOffset);

    /// <summary>Starts formatting <paramref name="source"/> and shows its formatted tab in place of
    /// <paramref name="shown"/>, the top line given by <paramref name="top"/>. Returns the message of a refusal (nothing
    /// changed then), or null.</summary>
    /// The search, filter and (on a reused copy) bookmarks of the formatted view are carried over: from
    /// <paramref name="shown"/> when it is a formatted tab, else from the last formatted view of <paramref name="source"/>.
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
        catch (Exception e)
        {
            // Whatever the cause, a key binding or a label click never ends in an unhandled exception.
            return $"Cannot format: {e.Message}";
        }
        var state = shown.FormattedFrom is not null ? shown.CaptureViewState() : source.SavedFormattedState;
        bool sourceFollow = DocumentViewModel.SourceOwnFollowOf(shown);
        var formatted = DocumentViewModel.CreateFormatted(source, session, sourceFollow);
        formatted.FormattedStateChanged += OnFormattedStateChanged;
        if (!Replace(shown, formatted))
        {
            _ = DisposeFormattedAsync(formatted, keepForReuse: false);   // closed meanwhile; never throws
            return null;
        }
        source.Follow = sourceFollow;   // a reformat of a following tab: the new one does not follow
        formatted.ShowAtTopWhenReady(top(formatted));
        if (state is not null) formatted.RestoreViewState(state);
        return null;
    }

    /// <summary>Shows the source tab of <paramref name="formatted"/> again at the same place and disposes the formatted
    /// tab (a complete copy is kept for reuse, unless <paramref name="keepForReuse"/> is false).</summary>
    private async Task SwitchToSourceAsync(DocumentViewModel formatted, bool keepForReuse = true)
    {
        var source = formatted.FormattedFrom!;
        long line = formatted.TopSourceLine();
        if (!Replace(formatted, source)) return;
        source.Follow = formatted.SourceOwnFollow;   // the source tab's own choice again
        source.SavedFormattedState = formatted.CaptureViewState();
        source.ShowLineAtTop(line);
        await DisposeFormattedAsync(formatted, keepForReuse);
    }

    /// <summary>Puts <paramref name="tab"/> at <paramref name="old"/>'s index in <see cref="Tabs"/>, selected when
    /// <paramref name="old"/> was, with <paramref name="old"/>'s Format Line panel open (on the matching line) or closed. False when
    /// <paramref name="old"/> is no longer a tab.</summary>
    private bool Replace(DocumentViewModel old, DocumentViewModel tab)
    {
        int index = Tabs.IndexOf(old);
        if (index < 0) return false;
        bool selected = ReferenceEquals(SelectedTab, old);
        old.CarryFormatLineTo(tab);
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

    /// <summary>Disposes a closed tab: a formatted tab with its session (the copy is deleted) and its source tab. A copy
    /// kept for reuse of the tab's file is deleted too (reuse is for switching within an open tab).</summary>
    private async Task DisposeTabAsync(DocumentViewModel tab)
    {
        if (tab.FormattedFrom is { } source)
        {
            await DisposeFormattedAsync(tab, keepForReuse: false);
            await source.DisposeAsync();
        }
        else await tab.DisposeAsync();
        FormattingSession.DiscardKeptCopy(tab.Path);
    }

    /// <summary>App shutdown: every formatted tab shows its source again, its formatting stops and its copy is deleted
    /// (the tabs are closed after).</summary>
    public Task CloseFormattedViewsAsync() =>
        Task.WhenAll(Tabs.Where(t => t.Session is not null).ToList().Select(t => SwitchToSourceAsync(t, keepForReuse: false)));

    /// <summary>True while a formatted tab is open (its copy is deleted at shutdown).</summary>
    public bool HasFormattedViews => Tabs.Any(t => t.Session is not null);

    /// <summary>UI thread: the session of <paramref name="sender"/> changed, or its source was replaced. A JSON Lines
    /// restart gave the session a new copy: the tab is rebuilt over it, at the record of the same source line. A JSON or
    /// XML source reloaded or rotated is formatted again (spec: reloading cancels the formatter).</summary>
    private void OnFormattedStateChanged(object? sender, EventArgs e)
    {
        if (sender is not DocumentViewModel { Session: { } session, FormattedFrom: { } source } formatted || formatted.IsDisposed)
            return;
        if (formatted.SourceReplaced && formatted.Format?.Format is not DocumentFormat.JsonLines)
        {
            formatted.SourceReplaced = false;
            _ = ReformatAsync(formatted, afterReload: true);   // never throws
            return;
        }
        if (!ReferenceEquals(session.Copy, formatted.Document) && Tabs.Contains(formatted))
        {
            long sourceLine = formatted.TopSourceLine();
            var state = formatted.CaptureViewState();
            var rebuilt = DocumentViewModel.CreateFormatted(source, session, formatted.SourceOwnFollow);
            rebuilt.FormattedStateChanged += OnFormattedStateChanged;
            Replace(formatted, rebuilt);
            if (formatted.Follow) rebuilt.Follow = true;   // still following: the end of the new copy
            else rebuilt.ShowAtTopWhenReady(rebuilt.RecordOfSourceLine(sourceLine));
            rebuilt.RestoreViewState(state);
            _ = DisposeFormattedAsync(formatted, keepForReuse: false, session: false);   // never throws
            return;
        }
        if (ReferenceEquals(formatted, SelectedTab)) NotifyFormatCommands();
    }

    /// <summary>Go › Next Format Error (F8).</summary>
    [RelayCommand(CanExecute = nameof(CanNextFormatError))]
    private Task NextFormatError() => SelectedTab?.NextFormatErrorAsync() ?? Task.CompletedTask;

    private bool CanNextFormatError() => SelectedTab is { Session: not null } or { IsYamlView: true };

    /// <summary>View › Reformat (F5): formats the source again (it changed, or writing stopped), keeping the place.</summary>
    [RelayCommand(CanExecute = nameof(CanReformat))]
    private Task Reformat() =>
        SelectedTab is { FormattedFrom: not null } formatted ? ReformatAsync(formatted, afterReload: false) : Task.CompletedTask;

    /// <summary>Formats the source of <paramref name="formatted"/> again in its place, keeping the top line (the one
    /// still awaited, if any); after a reload, once the source's format is detected again. Never throws.</summary>
    private async Task ReformatAsync(DocumentViewModel formatted, bool afterReload)
    {
        var source = formatted.FormattedFrom!;
        if (afterReload)
        {
            try { await source.FormatReady; } catch (Exception) { /* detection reports its own failures */ }
            if (formatted.IsDisposed || !Tabs.Contains(formatted)) return;
        }
        if (!IsFormattable(source.Format))
        {
            await SwitchToSourceAsync(formatted, keepForReuse: false);   // reloaded as another format
            return;
        }
        var top = TopAt(source, formatted.TopSourceOffset(), formatted.TopSourceLine());
        if (TryShowFormatted(source, formatted, top) is { } error)
        {
            await TabPrompt.ShowMessageAsync(FormattedViewTitle, error);
            return;
        }
        await DisposeFormattedAsync(formatted, keepForReuse: false);
    }

    private bool CanReformat() =>
        SelectedTab?.Session is { } s && (s.IsStale || s.StopReason is not null || s.Completion.IsFaulted);

    /// <summary>File › Save Formatted As…: copies the complete formatted copy to a file the user picks (through a
    /// temporary file moved over it, as exports are written).</summary>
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
        string full = RecentFileList.FullPath(target);
        if (RecentFileList.PathComparer.Equals(full, RecentFileList.FullPath(tab.Path))
            || RecentFileList.PathComparer.Equals(full, RecentFileList.FullPath(copy)))
        {
            await TabPrompt.ShowMessageAsync(FormattedViewTitle, ExportService.SameFileMessage);
            return;
        }
        try
        {
            await Task.Run(() => ExportService.CopyFile(copy, full, WrapSaveStream));
            StatusMessage = $"Saved {target}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await TabPrompt.ShowMessageAsync(FormattedViewTitle, $"Cannot save {target}: {ex.Message}");
        }
    }

    private bool CanSaveFormattedAs() => SelectedTab?.Session is { IsComplete: true };

    /// <summary>Test seam: wraps the stream Save Formatted As writes (a failing disk).</summary>
    internal Func<Stream, Stream>? WrapSaveStream { get; set; }
}
