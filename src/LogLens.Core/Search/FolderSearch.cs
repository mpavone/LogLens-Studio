using System.Runtime.CompilerServices;
using LogLens.Core.Documents;
using LogLens.Core.IO;

namespace LogLens.Core.Search;

/// <summary>A matching line: 0-based <paramref name="Line"/>, the first match on it (chars in the full line) and the
/// line's text (cut at the reader's byte cap).</summary>
public sealed record FileMatch(long Line, int MatchStart, int MatchLength, string LineText);

/// <summary>The outcome for one file: its matching lines, or why it was skipped (<paramref name="Skipped"/>).
/// <paramref name="Capped"/>: the search stopped in this file at the match cap.</summary>
public sealed record FileSearchResult(string Path, IReadOnlyList<FileMatch> Matches, string? Skipped = null, bool Capped = false)
{
    public bool Equals(FileSearchResult? other) =>
        other is not null && Path == other.Path && Skipped == other.Skipped && Capped == other.Capped
        && Matches.SequenceEqual(other.Matches);

    public override int GetHashCode() => HashCode.Combine(Path, Skipped, Capped, Matches.Count);
}

/// <summary>Starting file <paramref name="FileNumber"/> (1-based) of <paramref name="FileCount"/>.</summary>
public sealed record FolderSearchProgress(int FileNumber, int FileCount, string Path);

/// <summary>
/// Find in Files: searches files one after the other with <see cref="SearchEngine"/> (each file in parallel chunks).
/// Each file is opened read-only without monitoring (never locked) and closed right after. Yields a result for every
/// file with matches or skipped (binary, cannot be opened or read); stops after <c>maxMatches</c> matching lines.
/// </summary>
public sealed class FolderSearch(SearchEngine? engine = null, int maxMatches = FolderSearch.DefaultMaxMatches,
    int maxLineBytes = 64 * 1024)
{
    public const int DefaultMaxMatches = 100_000;
    public const string BinarySkipReason = "binary file";

    private readonly SearchEngine _engine = engine ?? new SearchEngine();

    private static readonly LogDocumentOptions Options = new() { MonitorChanges = false, LockMode = LockMode.None };

    /// <exception cref="InvalidSearchPatternException">The pattern is not usable (thrown before any file is read).</exception>
    public async IAsyncEnumerable<FileSearchResult> SearchAsync(IReadOnlyList<string> files, SearchQuery query,
        IProgress<FolderSearchProgress>? progress = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(query);
        LineMatcher.Create(query);   // validates the query up front
        int total = 0;
        for (int i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string path = files[i];
            progress?.Report(new FolderSearchProgress(i + 1, files.Count, path));
            var result = await SearchFileAsync(path, query, maxMatches - total, ct).ConfigureAwait(false);
            if (result is null) continue;
            total += result.Matches.Count;
            yield return result;
            if (result.Capped) yield break;
        }
    }

    /// <summary>The result of one file, or null when it has no match.</summary>
    private async Task<FileSearchResult?> SearchFileAsync(string path, SearchQuery query, int budget, CancellationToken ct)
    {
        LogDocument doc;
        try
        {
            doc = await Task.Run(() => LogDocument.Open(path, Options), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            return new FileSearchResult(path, [], ex.Message);
        }
        try
        {
            if (BinaryCheck.LooksBinary(doc)) return new FileSearchResult(path, [], BinarySkipReason);
            var matches = new List<FileMatch>();
            long lastLine = -1;
            bool capped = false;
            await foreach (var hit in _engine.FindAllAsync(doc, query, ct: ct).ConfigureAwait(false))
            {
                if (hit.Line == lastLine) continue;   // one entry per line: its first match
                if (matches.Count == budget)
                {
                    capped = true;
                    break;
                }
                lastLine = hit.Line;
                matches.Add(new FileMatch(hit.Line, hit.MatchStart, hit.MatchLength, doc.GetLine(hit.Line, maxLineBytes).Text));
            }
            return matches.Count == 0 && !capped ? null : new FileSearchResult(path, matches, null, capped);
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            return new FileSearchResult(path, [], ex.Message);   // e.g. deleted or truncated while searched
        }
        finally
        {
            await Task.Run(doc.Dispose, CancellationToken.None).ConfigureAwait(false);   // may wait for the indexer
        }
    }

    private static bool IsFileFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException
            or ObjectDisposedException or InvalidOperationException;
}
