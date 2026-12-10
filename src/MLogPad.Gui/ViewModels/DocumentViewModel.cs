using CommunityToolkit.Mvvm.ComponentModel;

namespace MLogPad.Gui.ViewModels;

/// <summary>Placeholder document tab; replaced in place by the real document view model (Task 7).</summary>
public partial class DocumentViewModel : ObservableObject
{
    public DocumentViewModel(string path)
    {
        Path = path;
        Title = System.IO.Path.GetFileName(path);
    }

    public string Path { get; }

    public string Title { get; }
}
