using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using MLogPad.Core.Documents;
using MLogPad.Core.Text;
using CoreLockMode = MLogPad.Core.IO.LockMode;

namespace MLogPad.Gui.ViewModels;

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

    /// <summary>"Lock: none (advisory)" on Linux/macOS, "Lock: none" on Windows; "Lock: detached" everywhere.</summary>
    [ObservableProperty]
    private string _lockMode = "";

    [ObservableProperty]
    private string _followState = "Follow: off";

    [ObservableProperty]
    private string _mode = "View";

    /// <summary>"", "File deleted or moved", or (Detached) "File not available".</summary>
    [ObservableProperty]
    private string _fileState = "";

    /// <summary>A running operation, e.g. "Copying 42%"; null when none.</summary>
    [ObservableProperty]
    private string? _activity;

    /// <summary>Reads the document's current state (cheap: no I/O).</summary>
    public void Update(LogDocument doc, bool follow)
    {
        Encoding = EncodingName(doc.Encoding);
        LineEnding = LineEndingName(doc.LfCount, doc.CrLfCount, doc.DominantLineEnding);
        Size = FormatSize(doc.ByteLength);
        Lines = FormatLines(doc.LineCount, doc.IsIndexComplete ? null : IndexingPercent(doc.IndexedBytes, doc.ByteLength));
        LockMode = LockLabel(doc.LockMode);
        FollowState = follow ? "Follow: on" : "Follow: off";
        FileState = !doc.IsDeleted ? ""
            : doc.LockMode == CoreLockMode.Detached ? "File not available" : "File deleted or moved";
    }

    /// <summary>Copy progress (0..1) as "Copying 42%"; null clears it.</summary>
    public void SetCopyProgress(double? fraction) =>
        Activity = fraction is { } f
            ? $"Copying {((int)Math.Floor(Math.Clamp(f, 0, 1) * 100)).ToString(CultureInfo.InvariantCulture)}%"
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

    internal static string LockLabel(CoreLockMode mode)
    {
        string name = mode.ToString().ToLowerInvariant();
        return mode == CoreLockMode.Detached || OperatingSystem.IsWindows() ? $"Lock: {name}" : $"Lock: {name} (advisory)";
    }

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
