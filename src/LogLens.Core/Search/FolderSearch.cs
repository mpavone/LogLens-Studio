using System.Runtime.CompilerServices;
using LogLens.Core.Documents;
using LogLens.Core.IO;

namespace LogLens.Core.Search;

/// <summary>A matching line: 0-based <paramref name="Line"/>, its first match (chars of the line's displayed text, cut
/// at the reader's byte cap; a match beyond the cut points at the cut, length 0) and a preview of at most
/// <see cref="FolderSearch.MaxPreviewChars"/> chars around it.</summary>
public sealed record FileMatch(long Line, int MatchStart, int MatchLength, string Preview);

/// <summary>Matching lines of file number <paramref name="FileNumber"/> (1-based in the list searched), or why it was
/// skipped (<paramref name="Skipped"/>). A file with many matches comes in several results (batches, in line order).
/// <paramref name="Capped"/>: the search stopped in this file at the match cap.</summary>
public sealed record FileSearchResult(string Path, int FileNumber, IReadOnlyList<FileMatch> Matches, string? Skipped = null,
    bool Capped = false)
{
    public bool Equals(FileSearchResult? other) =>
        other is not null && Path == other.Path && FileNumber == other.FileNumber && Skipped == other.Skipped
        && Capped == other.Capped && Matches.SequenceEqual(other.Matches);

    public override int GetHashCode() => HashCode.Combine(Path, FileNumber, Skipped, Capped, Matches.Count);
}

/// <summary>Searching file <paramref name="FileNumber"/> (1-based) of <paramref name="FileCount"/>: 0 when it starts,
/// then the fraction of its bytes searched.</summary>
public sealed record FolderSearchProgress(int FileNumber, int FileCount, string Path, double Fraction = 0);

/// <summary>
/// Find in Files: searches files one after the other with <see cref="SearchEngine"/> (each file in parallel chunks).
/// Each file is opened read-only without monitoring (never locked) and closed right after. Yields the matches of a file
/// in batches of at most <c>batchSize</c> lines (only a preview of each line is kept), and a result for each skipped
/// file (binary, cannot be opened or read, regular expression timed out); stops after <c>maxMatches</c> lines.
/// </summary>
public sealed class FolderSearch(SearchEngine? engine = null, int maxMatches = FolderSearch.DefaultMaxMatches,
    int maxLineBytes = FolderSearch.DefaultMaxLineBytes, int batchSize = FolderSearch.DefaultBatchSize)
{
    public const int DefaultMaxMatches = 100_000;
    public const int DefaultMaxLineBytes = 64 * 1024;
    public const int DefaultBatchSize = 1000;
    public const int MaxPreviewChars = 200;
    public const string BinarySkipReason = "binary file";

    private readonly SearchEngine _engine = engine ?? new SearchEngine();

    private static readonly LogDocumentOptions Options = new() { MonitorChanges = false, LockMode = LockMode.None };

    /// <summary>Throws <see cref="InvalidSearchPatternException"/> when the query cannot be used.</summary>
    public static void Validate(SearchQuery query) => LineMatcher.Create(query);

    /// <exception cref="InvalidSearchPatternException">The pattern is not usable (thrown before any file is read).</exception>
    public async IAsyncEnumerable<FileSearchResult> SearchAsync(IReadOnlyList<string> files, SearchQuery query,
        IProgress<FolderSearchProgress>? progress = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(query);
        Validate(query);
        int total = 0;
        for (int i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string path = files[i];
            int number = i + 1;
            progress?.Report(new FolderSearchProgress(number, files.Count, path));
            var fileProgress = progress is null ? null
                : new InlineProgress(f => progress.Report(new FolderSearchProgress(number, files.Count, path, f)));
            await foreach (var result in SearchFileAsync(path, number, query, maxMatches - total, fileProgress, ct)
                               .ConfigureAwait(false))
            {
                total += result.Matches.Count;
                yield return result;
                if (result.Capped) yield break;
            }
        }
    }

    /// <summary>The results of one file: batches of matches (none when it has no match), or one skipped result.</summary>
    private async IAsyncEnumerable<FileSearchResult> SearchFileAsync(string path, int number, SearchQuery query, int budget,
        IProgress<double>? progress, [EnumeratorCancellation] CancellationToken ct)
    {
        var (doc, openFailure) = await OpenAsync(path, ct).ConfigureAwait(false);
        if (doc is null)
        {
            yield return new FileSearchResult(path, number, [], openFailure);
            yield break;
        }
        try
        {
            if (BinaryCheck.LooksBinary(doc))
            {
                yield return new FileSearchResult(path, number, [], BinarySkipReason);
                yield break;
            }
            var hits = _engine.FindAllAsync(doc, query, progress, ct).GetAsyncEnumerator(ct);
            var batch = new List<FileMatch>();
            long lastLine = -1;
            int count = 0;
            while (true)
            {
                string? failure = null;
                bool more;
                try
                {
                    more = await hits.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is InvalidSearchPatternException || IsFileFailure(ex))
                {
                    // The query was validated: a pattern error here is a regex timeout on this file's text.
                    more = false;
                    failure = ex.Message;
                }
                if (failure is not null)
                {
                    await hits.DisposeAsync().ConfigureAwait(false);
                    if (batch.Count > 0) yield return new FileSearchResult(path, number, batch);
                    yield return new FileSearchResult(path, number, [], failure);
                    yield break;
                }
                if (!more) break;
                var hit = hits.Current;
                if (hit.Line == lastLine) continue;   // one entry per line: its first match
                if (count == budget)
                {
                    await hits.DisposeAsync().ConfigureAwait(false);
                    yield return new FileSearchResult(path, number, batch, null, Capped: true);
                    yield break;
                }
                lastLine = hit.Line;
                count++;
                batch.Add(Match(doc, hit));
                if (batch.Count == batchSize)
                {
                    yield return new FileSearchResult(path, number, batch);
                    batch = [];
                }
            }
            await hits.DisposeAsync().ConfigureAwait(false);
            if (batch.Count > 0) yield return new FileSearchResult(path, number, batch);
        }
        finally
        {
            await Task.Run(doc.Dispose, CancellationToken.None).ConfigureAwait(false);   // may wait for the indexer
        }
    }

    private static async Task<(LogDocument? Doc, string? Failure)> OpenAsync(string path, CancellationToken ct)
    {
        try
        {
            return (await Task.Run(() => LogDocument.Open(path, Options), ct).ConfigureAwait(false), null);
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            return (null, ex.Message);
        }
    }

    /// <summary>The match of <paramref name="hit"/> with a preview of its line (displayed part only).</summary>
    private FileMatch Match(LogDocument doc, SearchHit hit)
    {
        string text = doc.GetLine(hit.Line, maxLineBytes).Text;
        int start = hit.MatchStart, length = hit.MatchLength;
        if (start + length > text.Length) (start, length) = (text.Length, 0);   // beyond the cut: point at it
        return new FileMatch(hit.Line, start, length, LinePreview.Window(text, start, length, MaxPreviewChars));
    }

    private static bool IsFileFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or ObjectDisposedException;

    /// <summary>Reports on the caller's thread (no posting).</summary>
    private sealed class InlineProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
