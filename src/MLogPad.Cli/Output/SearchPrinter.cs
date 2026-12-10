using MLogPad.Core.Documents;

namespace MLogPad.Cli.Output;

/// <summary>Fetches the text of a 0-based line; false when it is not (or no longer) available.</summary>
internal delegate bool LineSource(long line, out string text);

/// <summary>
/// The one place that formats `search` output: matching lines (<c>N:</c> with line numbers), context lines
/// (<c>N-</c>) and the <c>--</c> separator between non-adjacent groups. Matching lines must be fed in
/// ascending order, each once; context is fetched from the document by line number, so nothing but a few
/// counters is kept however large the file. With a <paramref name="display"/> name every line starts with
/// <c>name:</c> (match) or <c>name-</c> (context), like grep on several files.
/// </summary>
internal sealed class SearchPrinter(LineWriter writer, LineSource source, bool lineNumbers, int context, string? display = null)
{
    public SearchPrinter(LineWriter writer, ITextDocument doc, bool lineNumbers, int context, string? display = null)
        : this(writer, (long line, out string text) =>
        {
            bool ok = doc.TryGetLine(line, out var l, int.MaxValue);
            text = ok ? l.Text : "";
            return ok;
        }, lineNumbers, context, display)
    {
    }

    private long _lastPrinted = -1;   // last line written (match or context)
    private long _lastMatch = -1;     // last matching line; its trailing context may still be owed
    private bool _anyPrinted;

    /// <summary>For input that is read once in order: offers a line that did not match; it is printed at
    /// once when it is trailing context of the last match.</summary>
    public void NonMatch(long line)
    {
        if (_lastMatch >= 0 && line == _lastPrinted + 1 && line <= _lastMatch + context) Print(line, '-');
    }

    /// <summary>Writes <paramref name="line"/>, with the context lines before it and the pending
    /// context after the previous match.</summary>
    public void Match(long line)
    {
        if (_lastMatch >= 0) PrintContext(_lastPrinted + 1, Math.Min(_lastMatch + context, line - 1));
        long start = Math.Max(_lastPrinted + 1, line - context);
        if (context > 0 && _anyPrinted && start > _lastPrinted + 1) writer.WriteLine("--");
        PrintContext(start, line - 1);
        Print(line, ':');
        _lastMatch = line;
    }

    /// <summary>Writes the trailing context of the last match.</summary>
    public void Finish()
    {
        if (_lastMatch >= 0) PrintContext(_lastPrinted + 1, _lastMatch + context);
    }

    private void PrintContext(long from, long to)
    {
        for (long i = from; i <= to; i++)
            if (!Print(i, '-')) return;
    }

    private bool Print(long line, char separator)
    {
        if (writer.PipeClosed || !source(line, out var text)) return false;
        if (display is not null)
        {
            writer.Write(display);
            writer.Write(separator.ToString());
        }
        if (lineNumbers)
        {
            writer.Write((line + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            writer.Write(separator.ToString());
        }
        writer.WriteLine(text);
        _lastPrinted = line;
        _anyPrinted = true;
        return true;
    }
}
