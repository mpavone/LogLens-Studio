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

    partial void OnFormatChanged(FormatDetection? value)
    {
        UpdateFormatLabel();
        OnGridFormatChanged(value);
        LeaveYamlViewUnlessYaml(value);
    }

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

    /// <summary>View As: the format is the user's choice from now on (CSV and TSV: the dialect is detected again with
    /// their delimiter preferred, and the grid takes it).</summary>
    internal void SetFormatOverride(DocumentFormat format)
    {
        if (!_formatEnabled) return;
        FormatOverride = format;
        _formatGeneration++;
        ApplyOverride(format, viewAs: true);
    }

    private void ApplyOverride(DocumentFormat format, bool viewAs = false)
    {
        if (format is DocumentFormat.Csv or DocumentFormat.Tsv)
        {
            FormatReady = DetectDialectAsync(format, _formatGeneration, viewAs);
            return;
        }
        FormatReady = Task.CompletedTask;
        Format = new FormatDetection(format);
    }

    /// <summary>View As CSV/TSV: <see cref="FormatDetector.DetectCsvDialect"/> with <c>,</c> (CSV) or tab (TSV) preferred
    /// — CSV takes the delimiter the content shows when it is not a tab — on the thread pool (reads at most 64 KiB).</summary>
    private async Task DetectDialectAsync(DocumentFormat format, int generation, bool viewAs)
    {
        char preferred = format == DocumentFormat.Tsv ? '\t' : ',';
        FormatDetection result;
        try
        {
            // CSV: the delimiter the content shows (";" in an Excel export), unless that is a tab or none.
            var dialect = await Task.Run(() =>
                format == DocumentFormat.Csv && FormatDetector.DetectCsvDialect(Document, null) is { Delimiter: not '\t' } found
                    ? found
                    : FormatDetector.DetectCsvDialect(Document, preferred));
            result = new FormatDetection(format, dialect?.Delimiter ?? preferred, dialect?.HasHeader ?? false);
        }
        catch (ObjectDisposedException) when (IsDisposed)
        {
            return;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"LogLens: CSV dialect detection of {Path} failed: {ex.Message}");
            result = new FormatDetection(format, preferred);
        }
        if (generation != _formatGeneration || IsDisposed) return;
        Format = result;
        if (viewAs) ApplyViewAsDialect(result);
    }

    /// <summary>An encoding reopen: the format of the tab it replaces, without detecting it again.</summary>
    internal void AdoptFormat(DocumentViewModel from)
    {
        _formatEnabled = from._formatEnabled;
        FormatOverride = from.FormatOverride;
        _formatGeneration++;
        FormatReady = Task.CompletedTask;
        Format = from.Format;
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
