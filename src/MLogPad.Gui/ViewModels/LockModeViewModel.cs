using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MLogPad.Core.Documents;
using MLogPad.Core.IO;

namespace MLogPad.Gui.ViewModels;

/// <summary>
/// The lock mode of one tab (spec §7.1): the selector's modes, the current mode and the always-visible indicator
/// <see cref="Label"/> (also shown by the status bar). UI thread; the reopen itself runs on the thread pool.
/// Before raising the lock to Write or Exclusive the user confirms when the file appears to be actively written
/// (it grew in the last <see cref="ActiveWriteWindow"/>), and with mandatory locks (Windows) while following,
/// because the logger's rotation would fail.
/// </summary>
public partial class LockModeViewModel : ObservableObject
{
    public const string ActivelyWrittenWarning =
        "This file appears to be actively written. Locking it may make the writing application fail.";
    public const string RotationWarning = "Locking will make the logger's rotation fail.";
    public const string ConfirmTitle = "Lock the file";
    public const string ErrorTitle = "Cannot change the lock mode";

    /// <summary>Growth within this time marks the file as actively written.</summary>
    public static readonly TimeSpan ActiveWriteWindow = TimeSpan.FromSeconds(5);

    private readonly LogDocument _document;
    private readonly IUserPrompt? _prompt;
    private readonly Func<bool> _follow;
    private readonly TimeProvider _time;
    private DateTimeOffset? _lastGrowth;
    private long _knownLength = -1;   // the document length at the last Refresh
    private bool _closed;             // the tab is closing: changes are dropped silently

    /// <param name="prompt">Asks for confirmation and reports failures; without one, confirmations are declined.</param>
    /// <param name="follow">Whether the tab follows the file (read when a change is requested).</param>
    public LockModeViewModel(LogDocument document, IUserPrompt? prompt, Func<bool> follow, TimeProvider? time = null)
    {
        _document = document ?? throw new ArgumentNullException(nameof(document));
        _prompt = prompt;
        _follow = follow ?? throw new ArgumentNullException(nameof(follow));
        _time = time ?? TimeProvider.System;
        Refresh();
    }

    /// <summary>The selectable modes, least to most restrictive.</summary>
    public IReadOnlyList<LockMode> Modes { get; } = [LockMode.Detached, LockMode.None, LockMode.Write, LockMode.Exclusive];

    [ObservableProperty]
    private LockMode _current;

    /// <summary>"Lock: &lt;mode&gt;", plus " (advisory)" where locks are advisory (Linux/macOS) and the mode holds one.</summary>
    [ObservableProperty]
    private string _label = "";

    /// <summary>Why the last change failed; null after a successful or declined change.</summary>
    [ObservableProperty]
    private string? _error;

    /// <summary>A change is running (the selector is disabled).</summary>
    [ObservableProperty]
    private bool _isBusy;

    /// <summary>Locks are enforced by the OS (Windows), so a lock makes a logger's rotation fail. Test seam.</summary>
    internal bool MandatoryLocks { get; init; } = !FileSource.LocksAreAdvisory;

    /// <summary>
    /// Reopens the file with <paramref name="mode"/> on the thread pool, after any confirmation. Returns true when the
    /// document now has <paramref name="mode"/>; false when declined, when another change is running, or when the
    /// change failed: then the message is in <see cref="Error"/> and shown to the user, and the previous mode is kept.
    /// </summary>
    public async Task<bool> ChangeAsync(LockMode mode)
    {
        if (IsBusy || _closed) return false;
        Refresh();
        if (mode == Current) return true;
        IsBusy = true;
        Error = null;
        try
        {
            if (Restrictiveness(mode) > Restrictiveness(Current) && mode is LockMode.Write or LockMode.Exclusive)
            {
                long known = _knownLength;   // as of the Refresh above: a check running meanwhile must not hide the growth
                bool written = GrewRecently() || await Task.Run(() => GrowsOnDisk(known));
                if (Warning(written, MandatoryLocks && _follow()) is { } question
                    && !(_prompt is { } prompt && await prompt.ConfirmAsync(ConfirmTitle, question)))
                    return false;
                if (_closed) return false;   // closed while the user was asked
            }
            await Task.Run(() => _document.ChangeLockMode(mode));
            return true;
        }
        catch (Exception ex) when (IsExpectedFailure(ex) && (_closed || ex is ObjectDisposedException))
        {
            return false;   // the tab closed meanwhile: nothing to report
        }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            Error = $"Cannot change the lock mode of {_document.Path} to {Name(mode)}: {OpenErrorMessage.Describe(ex)}";
            if (_prompt is { } prompt) await prompt.ShowMessageAsync(ErrorTitle, Error);
            return false;
        }
        finally
        {
            IsBusy = false;
            if (!_closed) Refresh();
        }
    }

    /// <summary>The tab is closing (before its document is disposed): later and pending changes return false
    /// without a message.</summary>
    internal void Close() => _closed = true;

    /// <summary>The document grew (an append was seen); starts the <see cref="ActiveWriteWindow"/>.</summary>
    public void NoteGrowth() => _lastGrowth = _time.GetUtcNow();

    /// <summary>Reads the document's mode (it may change without us: a failed rollback falls back to Detached) and
    /// notes growth since the last call (cheap, no I/O; called on every document event and before a change).</summary>
    public void Refresh()
    {
        long length = _document.ByteLength;
        if (_knownLength >= 0 && length > _knownLength) NoteGrowth();
        _knownLength = length;
        Current = _document.LockMode;
        Label = LabelFor(Current, FileSource.LocksAreAdvisory);
    }

    internal static string LabelFor(LockMode mode, bool advisory)
    {
        string label = "Lock: " + Name(mode);
        return advisory && mode != LockMode.Detached ? label + " (advisory)" : label;
    }

    [RelayCommand]
    private Task SelectAsync(LockMode mode) => ChangeAsync(mode);

    private static bool IsExpectedFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException
            or NotSupportedException;

    private static string Name(LockMode mode) => mode.ToString().ToLowerInvariant();

    private static int Restrictiveness(LockMode mode) => mode switch
    {
        LockMode.Detached => 0,
        LockMode.None => 1,
        LockMode.Write => 2,
        _ => 3,
    };

    private static string? Warning(bool activelyWritten, bool breaksRotation)
    {
        if (!activelyWritten && !breaksRotation) return null;
        var parts = new List<string>(3);
        if (activelyWritten) parts.Add(ActivelyWrittenWarning);
        if (breaksRotation) parts.Add(RotationWarning);
        parts.Add("Lock anyway?");
        return string.Join(" ", parts);
    }

    private bool GrewRecently() => _lastGrowth is { } t && _time.GetUtcNow() - t < ActiveWriteWindow;

    /// <summary>The file is longer than <paramref name="known"/>: growth not seen yet (thread pool: a metadata read).</summary>
    private bool GrowsOnDisk(long known)
    {
        try
        {
            var info = new FileInfo(_document.Path);
            return info.Exists && info.Length > known;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
