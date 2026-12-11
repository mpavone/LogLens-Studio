using System.Text;

namespace LogLens.Core.Tests.TestSupport;

/// <summary>A temporary file under the system temp directory, deleted on dispose.</summary>
public sealed class TempFile : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public string Path { get; }

    private TempFile()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "loglens-tests");
        Directory.CreateDirectory(dir);
        Path = System.IO.Path.Combine(dir, Guid.NewGuid().ToString("N") + ".log");
    }

    public static TempFile WithBytes(byte[] bytes)
    {
        var f = new TempFile();
        File.WriteAllBytes(f.Path, bytes);
        return f;
    }

    public static TempFile WithText(string text, Encoding? encoding = null)
    {
        encoding ??= Utf8NoBom;
        var preamble = encoding.GetPreamble();
        var body = encoding.GetBytes(text);
        return WithBytes([.. preamble, .. body]);
    }

    public void AppendBytes(byte[] bytes)
    {
        using var fs = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        fs.Write(bytes);
    }

    public void AppendText(string text) => AppendBytes(Utf8NoBom.GetBytes(text));

    public void Truncate(long length)
    {
        using var fs = new FileStream(Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        fs.SetLength(length);
    }

    public void Dispose()
    {
        try { File.Delete(Path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
