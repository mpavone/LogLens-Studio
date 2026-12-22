using System.Text;

namespace LogGen;

/// <summary>
/// Writes a deterministic synthetic log (ASCII content): timestamped records at DEBUG/INFO/WARN/ERROR,
/// about 5 % ERROR records followed by a 3–10 line .NET stack trace (one escaped field in JSON),
/// YAML: a stream of `---` documents (the end marker is a comment), optional 1 MiB lines (CSV: one record per event, the stack trace inside the quoted message), and a final marker line (<see cref="EndMarker"/>) ending with a line break.
/// </summary>
public sealed class LogGenerator
{
    /// <summary>Characters of the message of a long line (<see cref="LogGenOptions.LongLines"/>).</summary>
    public const int LongLineLength = 1 << 20;

    private const int BufferSize = 1 << 20;
    private const int FlushThreshold = BufferSize - 8192; // chars; a record never exceeds the slack
    private static readonly DateTime Start = new(2026, 12, 9, 0, 0, 0);

    private static readonly string[] Loggers =
    [
        "Contoso.Orders.OrderService", "Contoso.Orders.OrderRepository", "Contoso.Billing.InvoiceGenerator",
        "Contoso.Billing.PaymentGateway", "Contoso.Web.RequestLogger", "Contoso.Web.AuthMiddleware",
        "Contoso.Data.ConnectionPool", "Contoso.Data.SqlExecutor", "Contoso.Messaging.QueueConsumer",
        "Contoso.Messaging.QueuePublisher", "Contoso.Cache.RedisCache", "Contoso.Scheduler.JobRunner",
    ];

    private static readonly string[] Methods =
    [
        "ExecuteAsync", "ProcessMessage", "SaveChanges", "GetById", "Handle", "Invoke", "Publish",
        "ReadResponse", "Authorize", "Dispatch", "MoveNext", "Run",
    ];

    private static readonly string[] Exceptions =
    [
        "System.InvalidOperationException: Sequence contains no elements",
        "System.IO.IOException: Unable to read data from the transport connection",
        "System.NullReferenceException: Object reference not set to an instance of an object.",
        "System.ArgumentException: Value does not fall within the expected range.",
    ];

    private const string TimeoutException = "System.TimeoutException: The operation has timed out.";
    private const string LongLineAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

    private readonly LogGenOptions _options;
    private readonly Stream _output;
    private readonly Encoding _encoding;
    private readonly int _unitSize;
    private readonly string _newLine;
    private readonly char[] _chars = new char[BufferSize];
    private readonly byte[] _bytes;
    private int _charCount;
    private long _written;      // bytes flushed plus bytes pending in _chars
    private long _nextLongLine;
    private ulong _rng;
    private long _clockMs;
    private long _records;

    private LogGenerator(LogGenOptions options, Stream output)
    {
        _options = options;
        _output = output;
        _encoding = options.Encoding == LogEncoding.Utf16LE ? new UnicodeEncoding(false, true) : new UTF8Encoding(false);
        _unitSize = options.Encoding == LogEncoding.Utf16LE ? 2 : 1;
        _newLine = options.LineEnding == LogLineEnding.Crlf ? "\r\n" : "\n";
        _bytes = new byte[BufferSize * _unitSize];
        _nextLongLine = options.LongLineInterval;
        _rng = (ulong)options.Seed;
    }

    /// <summary>The last line of every generated file (without its line break).</summary>
    public static string EndMarker(long seed) => $"LOGLENS-LOGGEN END OF LOG seed={seed}";

    /// <summary>Writes the log to <paramref name="path"/> (replacing it) through a 1 MiB buffered stream.</summary>
    /// <returns>Bytes written.</returns>
    public static long GenerateFile(LogGenOptions options, string path)
    {
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, BufferSize);
        return Generate(options, file);
    }

    /// <summary>Writes the log to <paramref name="output"/>.</summary>
    /// <returns>Bytes written.</returns>
    public static long Generate(LogGenOptions options, Stream output)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentOutOfRangeException.ThrowIfNegative(options.SizeBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.LongLineInterval);
        return new LogGenerator(options, output).Run();
    }

    private long Run()
    {
        byte[] preamble = _encoding.GetPreamble();
        _output.Write(preamble);
        _written = preamble.Length;

        bool document = _options.Format is LogFormat.JsonDoc or LogFormat.XmlDoc;
        if (_options.Format == LogFormat.JsonDoc) Append("{\"records\":[");
        else if (_options.Format == LogFormat.XmlDoc)
        {
            Append(_options.Encoding == LogEncoding.Utf16LE
                ? "<?xml version=\"1.0\" encoding=\"utf-16\"?>"
                : "<?xml version=\"1.0\" encoding=\"utf-8\"?>");
            Append(_newLine);
            Append("<log>");
            Append(_newLine);
        }

        if (_options.Format == LogFormat.Csv)
        {
            char d = _options.Delimiter;
            Append("time" + d + "level" + d + "thread" + d + "logger" + d + "message");
            Append(_newLine);
        }

        while (_written < _options.SizeBytes)
        {
            if (_options.LongLines && !document && _options.Format != LogFormat.Jsonl && _written >= _nextLongLine)
            {
                WriteLongLine();
                while (_nextLongLine <= _written) _nextLongLine += _options.LongLineInterval;
            }
            else
            {
                WriteRecord();
            }
            if (_charCount >= FlushThreshold) Flush();
        }
        switch (_options.Format)
        {
            case LogFormat.JsonDoc:
                Append(_options.SingleLine ? "]}" : _newLine + "]}" + _newLine);
                break;
            case LogFormat.XmlDoc:
                Append("</log>");
                Append(_newLine);
                break;
            case LogFormat.Yaml:
                Append("# " + EndMarker(_options.Seed));
                Append(_newLine);
                break;
            case LogFormat.Jsonl:
                Append("{\"end\":\"" + EndMarker(_options.Seed) + "\"}");
                Append(_newLine);
                break;
            default:
                Append(EndMarker(_options.Seed));
                Append(_newLine);
                break;
        }
        Flush();
        _output.Flush();
        return _written;
    }

    private void WriteRecord()
    {
        _clockMs += Next(3);
        int roll = Next(100);
        string level = roll < 5 ? "ERROR" : roll < 15 ? "WARN" : roll < 75 ? "INFO" : "DEBUG";
        int thread = 1 + Next(32);
        string logger = Loggers[Next(Loggers.Length)];

        bool timeout;
        if (_options.Format == LogFormat.XmlDoc)
        {
            Append("<record time=\"");
            AppendTimestamp('T', '.');
            Append("Z\" level=\"");
            Append(level);
            Append("\" thread=\"");
            AppendNumber(thread, 1);
            Append("\"><logger>");
            Append(logger);
            Append("</logger><message>");
            timeout = AppendMessage(level);
            Append("</message>");
            if (level == "ERROR")
            {
                Append("<exception>");
                AppendStackTrace(timeout, _newLine);
                Append("</exception>");
            }
            Append("</record>");
            Append(_newLine);
            return;
        }

        if (_options.Format is LogFormat.Json or LogFormat.JsonDoc or LogFormat.Jsonl)
        {
            if (_options.Format == LogFormat.JsonDoc)
            {
                if (_records > 0) Append(",");
                if (!_options.SingleLine) Append(_newLine);
                _records++;
            }
            Append("{\"time\":\"");
            AppendTimestamp('T', '.');
            Append("Z\",\"level\":\"");
            Append(level);
            Append("\",\"thread\":");
            AppendNumber(thread, 1);
            Append(",\"logger\":\"");
            Append(logger);
            Append("\",\"message\":\"");
            timeout = AppendMessage(level);
            Append("\"");
            if (level == "ERROR")
            {
                Append(",\"exception\":\"");
                AppendStackTrace(timeout, "\\n");
                Append("\"");
            }
            Append("}");
            if (_options.Format != LogFormat.JsonDoc) Append(_newLine);
            return;
        }

        if (_options.Format == LogFormat.Yaml)
        {
            WriteYamlDocument(level, thread, logger);
            return;
        }

        if (_options.Format == LogFormat.Csv)
        {
            char d = _options.Delimiter;
            AppendTimestamp(' ', '.');
            Append(d);
            Append(level);
            Append(d);
            AppendNumber(thread, 1);
            Append(d);
            Append(logger);
            Append(d);
            int fieldStart = _charCount;
            timeout = AppendMessage(level);
            if (level == "ERROR")
            {
                Append(_newLine);
                AppendStackTrace(timeout, _newLine);
            }
            QuoteFieldIfNeeded(fieldStart, d);
            Append(_newLine);
            return;
        }

        if (_options.Format == LogFormat.Log4Net)
        {
            AppendTimestamp(' ', ',');
            Append(" [");
            AppendNumber(thread, 1);
            Append("] ");
            Append(level);
            Append(" ");
            Append(logger);
            Append(" - ");
        }
        else
        {
            AppendTimestamp(' ', '.');
            Append(" ");
            Append(level);
            Append(" ");
        }
        timeout = AppendMessage(level);
        Append(_newLine);
        if (level == "ERROR")
        {
            AppendStackTrace(timeout, _newLine);
            Append(_newLine);
        }
    }

    /// <summary>One YAML document: a mapping with a nested context, a flow sequence of tags, every 10th a stack block scalar, every 7th a leading comment.</summary>
    private void WriteYamlDocument(string level, int thread, string logger)
    {
        _records++;
        Append("---");
        Append(_newLine);
        if (_records % 7 == 0)
        {
            Append("# batch checkpoint ");
            AppendNumber(Next(1_000_000), 1);
            Append(_newLine);
        }
        Append("time: ");
        AppendTimestamp('T', '.');
        Append("Z");
        Append(_newLine);
        Append("level: ");
        Append(level);
        Append(_newLine);
        Append("service: ");
        Append(logger);
        Append(_newLine);
        Append("message: \"");
        bool timeout = AppendMessage(level);
        Append("\"");
        Append(_newLine);
        Append("context:");
        Append(_newLine);
        Append("  thread: ");
        AppendNumber(thread, 1);
        Append(_newLine);
        Append("  request: req-");
        AppendNumber(Next(1_000_000), 6);
        Append(_newLine);
        Append("  retry: ");
        Append(Next(2) == 0 ? "false" : "true");
        Append(_newLine);
        Append("tags: [");
        Append(Loggers[Next(Loggers.Length)].Split('.')[1].ToLowerInvariant());
        Append(", ");
        Append(level.ToLowerInvariant());
        Append(", ");
        Append(Methods[Next(Methods.Length)].ToLowerInvariant());
        Append("]");
        Append(_newLine);
        if (_records % 10 == 0)
        {
            Append("stack: |");
            Append(_newLine);
            Append("  ");
            AppendStackTrace(timeout, _newLine + "  ", 4);
            Append(_newLine);
        }
    }

    /// <summary>Wraps the field written since <paramref name="start"/> in quotes (doubling any quote) when it holds the delimiter, a quote or a line break.</summary>
    private void QuoteFieldIfNeeded(int start, char delimiter)
    {
        var field = _chars.AsSpan(start, _charCount - start);
        if (field.IndexOfAny(delimiter, '"', '\n') < 0 && field.IndexOf('\r') < 0) return;
        string text = field.ToString();
        _written -= (long)text.Length * _unitSize;
        _charCount = start;
        Append('"');
        Append(text.Replace("\"", "\"\""));
        Append('"');
    }

    /// <summary>Appends a message for <paramref name="level"/>; true when it reports a timeout.</summary>
    private bool AppendMessage(string level)
    {
        int id = Next(1_000_000);
        switch (level)
        {
            case "ERROR":
                switch (Next(4))
                {
                    case 0:
                        Append("Timeout after ");
                        AppendNumber(1000 + Next(29_000), 1);
                        Append(" ms calling payment-service for order ");
                        AppendNumber(id, 1);
                        return true;
                    case 1:
                        Append("Unhandled exception while processing request ");
                        AppendNumber(id, 1);
                        return false;
                    case 2:
                        Append("Failed to write record ");
                        AppendNumber(id, 1);
                        Append(": disk quota exceeded");
                        return false;
                    default:
                        Append("Message ");
                        AppendNumber(id, 1);
                        Append(" moved to dead-letter queue after 5 attempts");
                        return false;
                }
            case "WARN":
                if (Next(2) == 0)
                {
                    Append("Slow query: ");
                    AppendNumber(200 + Next(5000), 1);
                    Append(" ms for customer ");
                    AppendNumber(id, 1);
                }
                else
                {
                    Append("Retrying connection to db-");
                    AppendNumber(1 + Next(8), 1);
                    Append(".internal:5432 (attempt ");
                    AppendNumber(1 + Next(5), 1);
                    Append(")");
                }
                return false;
            case "INFO":
                switch (Next(3))
                {
                    case 0:
                        Append("Request ");
                        AppendNumber(id, 1);
                        Append(" GET /api/orders/");
                        AppendNumber(Next(100_000), 1);
                        Append(" completed with 200 in ");
                        AppendNumber(Next(900), 1);
                        Append(" ms");
                        break;
                    case 1:
                        Append(_options.Format == LogFormat.Csv ? "User \"user" : "User user");
                        AppendNumber(Next(5000), 1);
                        Append(_options.Format == LogFormat.Csv ? "\" logged in from 10.0." : " logged in from 10.0.");
                        AppendNumber(Next(256), 1);
                        Append(".");
                        AppendNumber(Next(256), 1);
                        if (_options.Format == LogFormat.Csv) Append(", new session");
                        break;
                    default:
                        Append("Processed batch ");
                        AppendNumber(id, 1);
                        Append(" with ");
                        AppendNumber(1 + Next(500), 1);
                        Append(" items");
                        break;
                }
                return false;
            default:
                Append("Cache ");
                Append(Next(4) == 0 ? "miss" : "hit");
                Append(" for key order:");
                AppendNumber(id, 1);
                Append(" (size ");
                AppendNumber(Next(65536), 1);
                Append(" bytes)");
                return false;
        }
    }

    /// <summary>3–10 lines: the exception line and 2–9 frames, joined by <paramref name="separator"/> (no trailing one).</summary>
    private void AppendStackTrace(bool timeout, string separator, int frameRange = 8)
    {
        Append(timeout ? TimeoutException : Exceptions[Next(Exceptions.Length)]);
        int frames = 2 + Next(frameRange);
        for (int i = 0; i < frames; i++)
        {
            Append(separator);
            string logger = Loggers[Next(Loggers.Length)];
            Append("   at ");
            Append(logger);
            Append(".");
            Append(Methods[Next(Methods.Length)]);
            Append("(String key, CancellationToken ct) in /src/");
            Append(logger.Replace('.', '/'));
            Append(".cs:line ");
            AppendNumber(10 + Next(900), 1);
        }
    }

    private void WriteLongLine()
    {
        _clockMs += Next(3);
        AppendTimestamp(' ', _options.Format == LogFormat.Log4Net ? ',' : '.');
        Append(_options.Format == LogFormat.Log4Net ? " [1] DEBUG Contoso.Web.RequestLogger - Payload " : " DEBUG Payload ");
        for (int left = LongLineLength; left > 0;)
        {
            int n = Math.Min(left, 4096);
            for (int i = 0; i < n; i++) Append(LongLineAlphabet[Next(LongLineAlphabet.Length)]);
            left -= n;
            if (_charCount >= FlushThreshold) Flush();
        }
        Append(_newLine);
    }

    private void AppendTimestamp(char dateTimeSeparator, char fractionSeparator)
    {
        var t = Start.AddMilliseconds(_clockMs);
        AppendNumber(t.Year, 4);
        Append('-');
        AppendNumber(t.Month, 2);
        Append('-');
        AppendNumber(t.Day, 2);
        Append(dateTimeSeparator);
        AppendNumber(t.Hour, 2);
        Append(':');
        AppendNumber(t.Minute, 2);
        Append(':');
        AppendNumber(t.Second, 2);
        Append(fractionSeparator);
        AppendNumber(t.Millisecond, 3);
    }

    private void AppendNumber(int value, int minDigits)
    {
        Span<char> digits = stackalloc char[11];
        int n = 0;
        do
        {
            digits[n++] = (char)('0' + value % 10);
            value /= 10;
        } while (value > 0 || n < minDigits);
        while (n > 0) Append(digits[--n]);
    }

    private void Append(char c)
    {
        _chars[_charCount++] = c;
        _written += _unitSize;
    }

    private void Append(string s)
    {
        s.CopyTo(_chars.AsSpan(_charCount));
        _charCount += s.Length;
        _written += (long)s.Length * _unitSize;
    }

    private void Flush()
    {
        int n = _encoding.GetBytes(_chars, 0, _charCount, _bytes, 0);
        _output.Write(_bytes, 0, n);
        _charCount = 0;
    }

    /// <summary>SplitMix64: stable across runtimes, unlike <see cref="Random"/> with a seed.</summary>
    private int Next(int max)
    {
        ulong z = _rng += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        return (int)((z >> 33) % (ulong)max);
    }
}
