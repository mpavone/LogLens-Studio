using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using LogLens.Core.Documents;
using LogLens.Core.Text;
using CoreLockMode = LogLens.Core.IO.LockMode;

namespace LogLens.Gui.ViewModels;

/// <summary>Status bar texts of one document tab (UI thread). Filled from the document by <see cref="Update"/>.</summary>
public partial class StatusBarViewModel : ObservableObject
{
    [ObservableProperty]
    private string _encoding = "";

    [ObservableProperty]
    private string _lineEnding = "";

    [ObservableProperty]
    private string _size = "";

    /// <summary>"1,234,567 lines" or "1,234,567 lines (indexing 42%)".</summary>
    [ObservableProperty]
    private string _lines = "";

    /// <summary>JSON Lines formatted view: "record N / M" (N = the source line of the top line's record, 1-based;
    /// M = the records formatted so far). CSV grid mode: "Indexing records P%" while the record index is built, then
    /// "record N / M" (N = the caret's data row, 1-based; M = the data rows). Null otherwise.</summary>
    [ObservableProperty]
    private string? _record;

    /// <summary>CSV grid mode: "Showing the first 16,384 of {n} columns" when the records have more fields than the grid
    /// shows (<see cref="Grid.CsvGridView.MaxColumns"/>); null otherwise.</summary>
    [ObservableProperty]
    private string? _columns;

    /// <summary>"Detached" for a Detached document, else "" (LogLens never locks files: None, the default, is not shown).</summary>
    [ObservableProperty]
    private string _readMode = "";

    /// <summary><see cref="DocumentViewModel.ModifiedNotice"/> for a few seconds after another program changed the
    /// file; null otherwise.</summary>
    [ObservableProperty]
    private string? _externalChange;

    [ObservableProperty]
    private string _followState = "Follow: off";

    [ObservableProperty]
    private string _mode = "View";

    /// <summary>"", "File deleted or moved", or (Detached) "File not available".</summary>
    [ObservableProperty]
    private string _fileState = "";

    /// <summary>A running operation, e.g. "Copying 42%" or "Exporting 42% — Esc to cancel"; null when none.</summary>
    [ObservableProperty]
    private string? _activity;

    /// <summary>Search state of the tab: "Searching…", "Search wrapped", "Not found"…; null when none.</summary>
    [ObservableProperty]
    private string? _search;

    /// <summary>Go to line and bookmarks: "Waiting for indexing…", "No bookmarks"…; null when none.</summary>
    [ObservableProperty]
    private string? _navigation;

    /// <summary>The formatted view's state: "Formatting 42%", "Formatted with errors (3)", "Formatted view incomplete: …",
    /// "Source changed — reformat (F5)"; null when none.</summary>
    [ObservableProperty]
    private string? _formatting;

    /// <summary>The detected format ("JSON", "JSON Lines", "XML", "YAML", "CSV ;", "TSV"); null = Text or the
    /// formatted view is off.</summary>
    [ObservableProperty]
    private string? _formatLabel;

    /// <summary>The status bar text of a detection; null for Text and for no detection.</summary>
    public static string? LabelFor(LogLens.Core.Formatting.FormatDetection? format) => format?.Format switch
    {
        LogLens.Core.Formatting.DocumentFormat.Json => "JSON",
        LogLens.Core.Formatting.DocumentFormat.JsonLines => "JSON Lines",
        LogLens.Core.Formatting.DocumentFormat.Xml => "XML",
        LogLens.Core.Formatting.DocumentFormat.Yaml => "YAML",
        LogLens.Core.Formatting.DocumentFormat.Csv => "CSV " + format.Delimiter,
        LogLens.Core.Formatting.DocumentFormat.Tsv => "TSV",
        _ => null,
    };

    /// <summary>The status bar text of a CSV dialect in use (the grid's): "TSV" for a tab, else "CSV" and the
    /// delimiter.</summary>
    public static string LabelFor(LogLens.Core.Csv.CsvDialect dialect) =>
        dialect.Delimiter == '\t' ? "TSV" : "CSV " + dialect.Delimiter;

    /// <summary>Reads the document's current state (cheap: no I/O).</summary>
    public void Update(LogDocument doc, bool follow)
    {
        Encoding = EncodingName(doc.Encoding);
        LineEnding = LineEndingName(doc.LfCount, doc.CrLfCount, doc.DominantLineEnding);
        Size = FormatSize(doc.ByteLength);
        Lines = FormatLines(doc.LineCount, doc.IsIndexComplete ? null : IndexingPercent(doc.IndexedBytes, doc.ByteLength));
        FollowState = follow ? "Follow: on" : "Follow: off";
        ReadMode = doc.LockMode == CoreLockMode.Detached ? "Detached" : "";
        FileState = !doc.IsDeleted ? ""
            : doc.LockMode == CoreLockMode.Detached ? "File not available" : "File deleted or moved";
    }

    /// <summary>Copy progress (0..1) as "Copying 42%"; null clears it.</summary>
    public void SetCopyProgress(double? fraction) =>
        Activity = fraction is { } f
            ? $"Copying {((int)Math.Floor(Math.Clamp(f, 0, 1) * 100)).ToString(CultureInfo.InvariantCulture)}%"
            : null;

    /// <summary>Export progress (0..1) as "Exporting 42% — Esc to cancel"; null clears it.</summary>
    public void SetExportProgress(double? fraction) =>
        Activity = fraction is { } f
            ? $"Exporting {((int)Math.Floor(Math.Clamp(f, 0, 1) * 100)).ToString(CultureInfo.InvariantCulture)}% — Esc to cancel"
            : null;

    /// <summary>1024-based units like the CLI's stats: bytes as an integer, larger values with one decimal.</summary>
    public static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (Math.Round(value, 1, MidpointRounding.AwayFromZero) >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0
            ? $"{bytes.ToString("N0", CultureInfo.InvariantCulture)} B"
            : $"{value.ToString("0.0", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    public static string FormatLines(long lines, int? indexingPercent)
    {
        string text = lines.ToString("N0", CultureInfo.InvariantCulture) + (lines == 1 ? " line" : " lines");
        return indexingPercent is { } p ? $"{text} (indexing {p.ToString(CultureInfo.InvariantCulture)}%)" : text;
    }

    private static int IndexingPercent(long indexed, long length) =>
        length <= 0 ? 0 : (int)Math.Clamp(indexed * 100.0 / length, 0, 99);

    private static string EncodingName(DetectedEncoding e) => e.Kind switch
    {
        TextEncodingKind.Utf8 => "UTF-8",
        TextEncodingKind.Utf8Bom => "UTF-8 (BOM)",
        TextEncodingKind.Utf16LE => "UTF-16 LE",
        TextEncodingKind.Utf16BE => "UTF-16 BE",
        _ => e.Encoding.WebName,
    };

    /// <summary>`lf` counts every LF including those of CRLF pairs; "Mixed" when both kinds occur.</summary>
    private static string LineEndingName(long lf, long crlf, LineEnding dominant)
    {
        if (lf == 0) return dominant == Core.Text.LineEnding.CrLf ? "CRLF" : "LF";
        if (crlf == 0) return "LF";
        return crlf == lf ? "CRLF" : "Mixed";
    }
}
