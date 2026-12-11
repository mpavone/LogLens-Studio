using CommunityToolkit.Mvvm.ComponentModel;

namespace LogLens.Gui.ViewModels;

/// <summary>
/// One result of a find-all: a matching document line and a preview of its text (at most
/// <see cref="FindAllViewModel.MaxPreviewChars"/> chars around the first hit). The preview is read on the thread pool
/// the first time it is asked for (a list row bound to it is realized) and is null until it arrives. UI thread.
/// </summary>
public sealed partial class FindAllItem : ObservableObject
{
    private readonly Action<FindAllItem>? _loadPreview;
    private bool _previewRequested;
    private string? _preview;

    internal FindAllItem(long documentLine, Action<FindAllItem>? loadPreview)
    {
        DocumentLine = documentLine;
        _loadPreview = loadPreview;
    }

    /// <summary>0-based document line.</summary>
    public long DocumentLine { get; }

    /// <summary>1-based line number, as shown.</summary>
    public long LineNumber => DocumentLine + 1;

    /// <summary>Text around the first hit; null while it loads. Reading it starts the load.</summary>
    public string? Preview
    {
        get
        {
            if (!_previewRequested)
            {
                _previewRequested = true;
                _loadPreview?.Invoke(this);
            }
            return _preview;
        }
        internal set => SetProperty(ref _preview, value);
    }
}
