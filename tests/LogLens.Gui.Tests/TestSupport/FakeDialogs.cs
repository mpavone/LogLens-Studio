using LogLens.Gui.ViewModels;

namespace LogLens.Gui.Tests.TestSupport;

/// <summary>Answers the main window's dialogs with preset values and records what was asked.</summary>
internal sealed class FakeDialogs : IAppDialogs
{
    public IReadOnlyList<string> FilesToOpen { get; set; } = [];
    public long? LineAnswer { get; set; }
    public FontChoice? FontAnswer { get; set; }
    public int FilePickerCalls { get; private set; }
    /// <summary>When set, every dialog throws it.</summary>
    public Exception? Failure { get; set; }
    public List<(long KnownLines, bool Indexing)> LineQuestions { get; } = [];

    public Task<IReadOnlyList<string>> PickFilesToOpenAsync()
    {
        FilePickerCalls++;
        if (Failure is { } f) return Task.FromException<IReadOnlyList<string>>(f);
        return Task.FromResult(FilesToOpen);
    }

    public Task<long?> AskLineNumberAsync(long knownLines, bool indexing)
    {
        LineQuestions.Add((knownLines, indexing));
        return Task.FromResult(LineAnswer);
    }

    /// <summary>The Go to Column answer (null = cancelled).</summary>
    public string? ColumnAnswer { get; set; }
    public int ColumnQuestions { get; private set; }

    public Task<string?> AskColumnAsync()
    {
        ColumnQuestions++;
        return Task.FromResult(ColumnAnswer);
    }

    /// <summary>The save picker's answer (null = cancelled).</summary>
    public string? ExportTarget { get; set; }
    public List<(string SuggestedName, string? Folder)> ExportQuestions { get; } = [];

    public Task<string?> PickExportTargetAsync(string suggestedName, string? folder)
    {
        ExportQuestions.Add((suggestedName, folder));
        if (Failure is { } f) return Task.FromException<string?>(f);
        return Task.FromResult(ExportTarget);
    }

    /// <summary>The folder picker's answer (null = cancelled).</summary>
    public string? FolderToOpen { get; set; }
    public int FolderPickerCalls { get; private set; }

    public Task<string?> PickFolderAsync(string title)
    {
        FolderPickerCalls++;
        if (Failure is { } f) return Task.FromException<string?>(f);
        return Task.FromResult(FolderToOpen);
    }

    public Task<FontChoice?> AskFontAsync(FontChoice current) =>
        Failure is { } f ? Task.FromException<FontChoice?>(f) : Task.FromResult(FontAnswer);
}
