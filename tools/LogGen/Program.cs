using System.Diagnostics;
using LogGen;

// dotnet run -c Release --project tools/LogGen -- --out <path> --size <e.g. 2GB>
//   [--format plain|log4net|json|json-doc|jsonl|xml-doc|csv|yaml] [--line-endings lf|crlf] [--encoding utf8|utf16le] [--seed N] [--long-lines] [--single-line] [--delimiter ,|;|tab]
const string Usage = "usage: LogGen --out <path> --size <e.g. 2GB> [--format plain|log4net|json|json-doc|jsonl|xml-doc|csv|yaml] " +
                     "[--line-endings lf|crlf] [--encoding utf8|utf16le] [--seed N] [--long-lines] [--single-line] [--delimiter ,|;|tab]";

string? output = null;
var options = new LogGenOptions();
bool sizeGiven = false;
bool delimiterGiven = false;
try
{
    for (int i = 0; i < args.Length; i++)
    {
        string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
        switch (args[i])
        {
            case "--out": output = Value(); break;
            case "--size": options = options with { SizeBytes = LogGenOptions.ParseSize(Value()) }; sizeGiven = true; break;
            case "--format":
                options = options with
                {
                    Format = Value().ToLowerInvariant() switch
                    {
                        "plain" => LogFormat.Plain,
                        "log4net" => LogFormat.Log4Net,
                        "json" => LogFormat.Json,
                        "json-doc" => LogFormat.JsonDoc,
                        "jsonl" => LogFormat.Jsonl,
                        "xml-doc" => LogFormat.XmlDoc,
                        "csv" => LogFormat.Csv,
                        "yaml" => LogFormat.Yaml,
                        var v => throw new ArgumentException($"Unknown format '{v}'."),
                    },
                };
                break;
            case "--line-endings":
                options = options with
                {
                    LineEnding = Value().ToLowerInvariant() switch
                    {
                        "lf" => LogLineEnding.Lf,
                        "crlf" => LogLineEnding.Crlf,
                        var v => throw new ArgumentException($"Unknown line ending '{v}'."),
                    },
                };
                break;
            case "--encoding":
                options = options with
                {
                    Encoding = Value().ToLowerInvariant() switch
                    {
                        "utf8" => LogEncoding.Utf8,
                        "utf16le" => LogEncoding.Utf16LE,
                        var v => throw new ArgumentException($"Unknown encoding '{v}'."),
                    },
                };
                break;
            case "--seed": options = options with { Seed = long.Parse(Value(), System.Globalization.CultureInfo.InvariantCulture) }; break;
            case "--long-lines": options = options with { LongLines = true }; break;
            case "--delimiter":
                options = options with
                {
                    Delimiter = Value().ToLowerInvariant() switch
                    {
                        "," => ',',
                        ";" => ';',
                        "tab" => '\t',
                        var v => throw new ArgumentException($"Unknown delimiter '{v}' (use , ; or tab)."),
                    },
                };
                delimiterGiven = true;
                break;
            case "--single-line": options = options with { SingleLine = true }; break;
            default: throw new ArgumentException($"Unknown argument '{args[i]}'.");
        }
    }
    if (output is null || !sizeGiven) throw new ArgumentException("--out and --size are required.");
    if (options.SingleLine && options.Format != LogFormat.JsonDoc) throw new ArgumentException("--single-line applies to --format json-doc only.");
    if (options.LongLines && options.Format is LogFormat.JsonDoc or LogFormat.Jsonl or LogFormat.XmlDoc or LogFormat.Csv or LogFormat.Yaml) throw new ArgumentException("--long-lines does not apply to json-doc, jsonl, xml-doc, csv or yaml.");
    if (delimiterGiven && options.Format != LogFormat.Csv) throw new ArgumentException("--delimiter applies to --format csv only.");
}
catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine(Usage);
    return 2;
}

var watch = Stopwatch.StartNew();
long bytes = LogGenerator.GenerateFile(options, output);
Console.WriteLine($"Wrote {bytes:N0} bytes to {output} in {watch.Elapsed.TotalSeconds:F1} s " +
                  $"({bytes / watch.Elapsed.TotalSeconds / (1 << 20):F0} MiB/s).");
return 0;
