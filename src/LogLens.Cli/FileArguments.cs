namespace LogLens.Cli;

/// <summary>One file operand: a path, stdin ("-"), or an expansion error.</summary>
internal sealed record FileArgument(string Display, string? Path, bool IsStdin, string? Error);

internal static class FileArguments
{
    /// <summary>
    /// Expands operands. Only the file-name part may contain '*' or '?'; matches are sorted
    /// ordinally. A pattern with no match, or whose directory cannot be listed, yields an entry with
    /// <see cref="FileArgument.Error"/> set.
    /// </summary>
    public static IReadOnlyList<FileArgument> Expand(IEnumerable<string> args)
    {
        var result = new List<FileArgument>();
        foreach (var arg in args)
        {
            if (arg == "-") { result.Add(new FileArgument("-", null, true, null)); continue; }

            var name = Path.GetFileName(arg);
            if (name.IndexOfAny(['*', '?']) < 0) { result.Add(new FileArgument(arg, arg, false, null)); continue; }

            var dir = Path.GetDirectoryName(arg);
            var searchDir = string.IsNullOrEmpty(dir) ? "." : dir;
            var matches = new List<string>();
            try
            {
                if (Directory.Exists(searchDir))
                {
                    foreach (var f in Directory.EnumerateFiles(searchDir, name))
                        matches.Add(string.IsNullOrEmpty(dir) ? Path.GetFileName(f) : Path.Combine(dir, Path.GetFileName(f)));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // An unreadable directory is an error for this argument only; the others still run.
                result.Add(new FileArgument(arg, null, false, CliApp.Describe(ex)));
                continue;
            }
            if (matches.Count == 0)
            {
                result.Add(new FileArgument(arg, null, false, "No such file or directory"));
                continue;
            }
            matches.Sort(StringComparer.Ordinal);
            foreach (var m in matches) result.Add(new FileArgument(m, m, false, null));
        }
        return result;
    }
}
