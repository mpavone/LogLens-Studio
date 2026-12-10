using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using MLogPad.Gui.Settings;

namespace MLogPad.Gui.Views;

/// <summary>Content of one document tab: the log text view, configured from the application settings.
/// The document and rows are bound by the document view model (Task 7).</summary>
public partial class DocumentView : UserControl
{
    public DocumentView()
    {
        InitializeComponent();
        ApplySettings((Application.Current as App)?.Settings ?? new AppSettings());
    }

    /// <summary>Font (null or blank = the default monospace list), size and tab width.</summary>
    public void ApplySettings(AppSettings settings)
    {
        TextView.FontFamily = string.IsNullOrWhiteSpace(settings.FontFamily) ? null : new FontFamily(settings.FontFamily);
        TextView.FontSize = settings.FontSize;
        TextView.TabWidth = settings.TabWidth;
    }
}
