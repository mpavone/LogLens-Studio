using System.CommandLine;
using System.Text;
using MLogPad.Core.Documents;
using MLogPad.Core.IO;
using MLogPad.Core.Text;

namespace MLogPad.Cli;

/// <summary>The requested --encoding is unknown or rejected by Core.</summary>
internal sealed class UnsupportedEncodingException(string name)
    : Exception($"Unsupported encoding '{name}'");

/// <summary>The global file-reading options. One instance per command tree (options keep parent lists).</summary>
internal sealed class CommonOptions
{
    public readonly Option<string> Lock = CreateLock();
    public readonly Option<string?> Encoding = new("--encoding")
    {
        Description = "Force the text encoding (Encoding.GetEncoding name or code page); UTF-32, UTF-7 and non-ASCII-compatible encodings are rejected.",
    };

    private static Option<string> CreateLock()
    {
        var o = new Option<string>("--lock")
        {
            Description = "File lock mode: detached, none, write or exclusive.",
            DefaultValueFactory = _ => "none",
        };
        o.AcceptOnlyFromAmong("detached", "none", "write", "exclusive");
        return o;
    }

    /// <summary>Adds the global file-reading options to a command.</summary>
    public void AddTo(Command command)
    {
        command.Options.Add(Lock);
        command.Options.Add(Encoding);
    }

    /// <exception cref="UnsupportedEncodingException">--encoding is not usable.</exception>
    public LogDocumentOptions ToDocumentOptions(ParseResult r, bool monitorChanges)
    {
        var lockMode = r.GetValue(Lock)!.ToLowerInvariant() switch
        {
            "detached" => LockMode.Detached,
            "write" => LockMode.Write,
            "exclusive" => LockMode.Exclusive,
            _ => LockMode.None,
        };
        return new LogDocumentOptions
        {
            LockMode = lockMode,
            EncodingOverride = ResolveEncoding(r.GetValue(Encoding)),
            MonitorChanges = monitorChanges,
        };
    }

    private static System.Text.Encoding? ResolveEncoding(string? name)
    {
        if (name is null) return null;
        System.Text.Encoding enc;
        try
        {
            System.Text.Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            enc = int.TryParse(name, out var cp) ? System.Text.Encoding.GetEncoding(cp) : System.Text.Encoding.GetEncoding(name);
            EncodingDetector.FromEncoding(enc, default);   // Core's rejection rules
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new UnsupportedEncodingException(name);
        }
        return enc;
    }
}
