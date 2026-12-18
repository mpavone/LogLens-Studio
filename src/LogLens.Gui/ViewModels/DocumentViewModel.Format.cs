using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using LogLens.Core.Formatting;

namespace LogLens.Gui.ViewModels;

/// <summary>Format detection of the tab (View › Formatted View): the detected or chosen format and its status bar label.</summary>
public partial class DocumentViewModel
{
    private bool _formatEnabled;
    private int _formatGeneration;   // a detection ends unseen when a newer one (or a switch-off) started meanwhile

    /// <summary>The format of the document; null while the feature is off or detection has not ended.</summary>
    [ObservableProperty]
    private FormatDetection? _format;

    /// <summary>The formatted view is shown (set by the toggle).</summary>
    [ObservableProperty]
    private bool _isFormatted;

    /// <summary>The format the user chose with View As; wins over detection.</summary>
    internal DocumentFormat? FormatOverride { get; private set; }

    /// <summary>Completes when the detection started last has ended (tests).</summary>
    internal Task FormatReady { get; private set; } = Task.CompletedTask;

    partial void OnFormatChanged(FormatDetection? value) => Status.FormatLabel = StatusBarViewModel.LabelFor(value);

    /// <summary>Turns the feature on (detecting, or applying <paramref name="formatOverride"/>) or off (clears
    /// <see cref="Format"/>).</summary>
    internal void ConfigureFormat(bool enabled, DocumentFormat? formatOverride)
    {
        _formatEnabled = enabled;
        FormatOverride = formatOverride;
        _formatGeneration++;
        if (!enabled)
        {
            FormatReady = Task.CompletedTask;
            Format = null;
        }
        else if (formatOverride is { } f) ApplyOverride(f);
        else FormatReady = DetectFormatAsync(_formatGeneration);
    }

    /// <summary>View As: the format is the user's choice from now on.</summary>
    internal void SetFormatOverride(DocumentFormat format)
    {
        if (!_formatEnabled) return;
        FormatOverride = format;
        _formatGeneration++;
        ApplyOverride(format);
    }

    private void ApplyOverride(DocumentFormat format)
    {
        FormatReady = Task.CompletedTask;
        Format = new FormatDetection(format, format switch { DocumentFormat.Csv => ',', DocumentFormat.Tsv => '\t', _ => '\0' });
    }

    /// <summary>After a reload or rotation the content may be another format (unless the user chose one).</summary>
    private void RedetectFormat()
    {
        if (_formatEnabled && FormatOverride is null) FormatReady = DetectFormatAsync(++_formatGeneration);
    }

    private async Task DetectFormatAsync(int generation)
    {
        FormatDetection result;
        try
        {
            result = await Task.Run(() => FormatDetector.Detect(Document, Path));   // reads at most 64 KiB
        }
        catch (ObjectDisposedException) when (IsDisposed)
        {
            return;   // the tab closed meanwhile: nothing to report
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"LogLens: format detection of {Path} failed: {ex.Message}");
            result = new FormatDetection(DocumentFormat.Text);
        }
        if (generation == _formatGeneration && !IsDisposed) Format = result;
    }
}
