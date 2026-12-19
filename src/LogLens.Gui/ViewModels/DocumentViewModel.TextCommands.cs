using CommunityToolkit.Mvvm.Input;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// The text commands of a tab, shared by the text's context menu and the Edit menu: copy and select all (carried out
/// by the view, which owns the caret and the clipboard: <see cref="CopyRequested"/>, <see cref="SelectAllRequested"/>)
/// and find / find all of the selected text, searched literally.
/// </summary>
public partial class DocumentViewModel
{
    /// <summary>Longest selection offered as a search pattern.</summary>
    public const int MaxSelectionSearchChars = 256;

    /// <summary>Characters of the selection shown in the find items' labels.</summary>
    public const int MaxSelectionLabelChars = 30;

    private string? _selectionSearchText;

    /// <summary>The selection as a search pattern: within one line, non-empty, at most
    /// <see cref="MaxSelectionSearchChars"/>; null otherwise or while the view has not reported it.</summary>
    public string? SelectionSearchText => _selectionSearchText;

    /// <summary>The selection is not empty.</summary>
    public bool HasSelection => SelectionAnchor != SelectionCaret;

    public string FindSelectionLabel => _selectionSearchText is { } t ? $"Find \"{LabelText(t)}\"" : "Find Selection";

    public string FindAllSelectionLabel => _selectionSearchText is { } t ? $"Find All \"{LabelText(t)}\"" : "Find All of Selection";

    /// <summary>Raised (UI thread) when the view should copy its selection to the clipboard.</summary>
    public event EventHandler? CopyRequested;

    /// <summary>Raised (UI thread) when the view should select every row.</summary>
    public event EventHandler? SelectAllRequested;

    private static string LabelText(string text) =>
        text.Length <= MaxSelectionLabelChars ? text : text[..MaxSelectionLabelChars] + "…";

    /// <summary>The selection changed: refreshes the search text, the labels and the commands' enablement.</summary>
    private void UpdateTextCommands(string? searchText)
    {
        _selectionSearchText = string.IsNullOrEmpty(searchText) || searchText.Length > MaxSelectionSearchChars ? null : searchText;
        OnPropertyChanged(nameof(SelectionSearchText));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(FindSelectionLabel));
        OnPropertyChanged(nameof(FindAllSelectionLabel));
        CopyCommand.NotifyCanExecuteChanged();
        FindSelectionCommand.NotifyCanExecuteChanged();
        FindAllSelectionCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Edit › Copy, context menu Copy.</summary>
    [RelayCommand(CanExecute = nameof(CanCopy))]
    private void Copy() => CopyRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Edit › Select All, context menu Select All.</summary>
    [RelayCommand]
    private void SelectAll() => SelectAllRequested?.Invoke(this, EventArgs.Empty);

    private bool CanFindSelection() => _selectionSearchText is not null && !IsGridView;

    /// <summary>The text's selection, or (grid mode) the grid's: the grid always has a caret cell.</summary>
    private bool CanCopy() => HasSelection || IsGridView;

    /// <summary>Find "‹selection›": the selected text as a literal pattern in the search bar, then find next.</summary>
    [RelayCommand(CanExecute = nameof(CanFindSelection), AllowConcurrentExecutions = true)]
    private Task FindSelection()
    {
        if (!UseSelectionAsPattern()) return Task.CompletedTask;
        Search.OpenCommand.Execute(null);
        return Search.FindNextAsync();
    }

    /// <summary>Find All "‹selection›": the same query, then find all.</summary>
    [RelayCommand(CanExecute = nameof(CanFindSelection), AllowConcurrentExecutions = true)]
    private Task FindAllSelection() => UseSelectionAsPattern() ? RunFindAll() : Task.CompletedTask;

    /// <summary>Puts the selection in the search bar as a literal pattern (match case and whole word unchanged).</summary>
    private bool UseSelectionAsPattern()
    {
        if (_selectionSearchText is not { } text) return false;
        Search.Regex = false;
        Search.Pattern = text;
        return true;
    }
}
