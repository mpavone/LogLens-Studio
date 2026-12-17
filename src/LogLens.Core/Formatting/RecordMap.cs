using System.Globalization;
using LogLens.Core.Viewing;

namespace LogLens.Core.Formatting;

/// <summary>
/// The records of a formatted copy: source line and first formatted line of each. Append-only with one writer;
/// readers take no lock and only see fully written entries.
/// </summary>
public sealed class RecordMap : ILineLabels
{
    private (long SourceLine, long First)[] _records = new (long, long)[64];
    private int _count;
    private long _linesWritten;

    public long Count => Volatile.Read(ref _count);

    /// <summary>Tells the map how many formatted lines exist (the extent of the last record).</summary>
    public void UpdateLinesWritten(long linesWritten) => Volatile.Write(ref _linesWritten, linesWritten);

    public void Add(long sourceLine, long firstFormattedLine)
    {
        var array = _records;
        if (_count == array.Length)
        {
            array = new (long, long)[array.Length * 2];
            Array.Copy(_records, array, _count);
            Volatile.Write(ref _records, array);
        }
        array[_count] = (sourceLine, firstFormattedLine);
        Volatile.Write(ref _count, _count + 1);
    }

    /// <summary>The 0-based source line of the record containing <paramref name="formattedLine"/>, or -1.</summary>
    public long SourceLineOf(long formattedLine)
    {
        int index = RecordIndexOf(formattedLine, out var array);
        return index < 0 ? -1 : array[index].SourceLine;
    }

    /// <summary>The index of the record containing <paramref name="formattedLine"/>, or -1 (before the first record).</summary>
    public long RecordIndexOf(long formattedLine) => RecordIndexOf(formattedLine, out _);

    /// <summary>The first formatted line and the line count of record <paramref name="recordIndex"/> (the blank
    /// separator after it included, except for the last record); (-1, 0) outside the records.</summary>
    public (long First, long Count) RangeOf(long recordIndex)
    {
        int count = Volatile.Read(ref _count);
        if (recordIndex < 0 || recordIndex >= count) return (-1, 0);
        var array = Volatile.Read(ref _records);
        long first = array[recordIndex].First;
        long end = recordIndex + 1 < count ? array[recordIndex + 1].First : Volatile.Read(ref _linesWritten);
        return (first, Math.Max(0, end - first));
    }

    /// <summary>The first formatted line of the record for <paramref name="sourceLine"/>, or -1.</summary>
    public long FirstLineOfSourceLine(long sourceLine)
    {
        int count = Volatile.Read(ref _count);
        var array = Volatile.Read(ref _records);
        int lo = 0, hi = count - 1;
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            long value = array[mid].SourceLine;
            if (value == sourceLine) return array[mid].First;
            if (value < sourceLine) lo = mid + 1; else hi = mid - 1;
        }
        return -1;
    }

    public string? Label(long documentLine)
    {
        int index = RecordIndexOf(documentLine, out var array);
        if (index < 0 || array[index].First != documentLine) return null;
        return (array[index].SourceLine + 1).ToString("N0", CultureInfo.InvariantCulture);
    }

    public string? LastLabel
    {
        get
        {
            int count = Volatile.Read(ref _count);
            if (count == 0) return null;
            return (Volatile.Read(ref _records)[count - 1].SourceLine + 1).ToString("N0", CultureInfo.InvariantCulture);
        }
    }

    private int RecordIndexOf(long formattedLine, out (long SourceLine, long First)[] array)
    {
        int count = Volatile.Read(ref _count);
        array = Volatile.Read(ref _records);
        int lo = 0, hi = count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (array[mid].First <= formattedLine) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return found;
    }
}
