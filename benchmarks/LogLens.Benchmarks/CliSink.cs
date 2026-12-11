using System.Diagnostics;
using System.Text;
using LogLens.Cli;

namespace LogLens.Benchmarks;

/// <summary>
/// Runs <c>loglens</c> in-process the way Program.cs does: stdout is a 64 KiB UTF-8 <see cref="StreamWriter"/>
/// (AutoFlush off, flushed at the end) over a stream that discards the bytes, so formatting and encoding are
/// measured but no I/O. The stream counts the bytes and records when the first ones reached it.
/// </summary>
internal sealed class CliSink : Stream
{
    private long _start;

    public long Bytes { get; private set; }

    /// <summary>Stopwatch ticks from the start of the run to the first bytes reaching "stdout"; -1 if none.</summary>
    public long FirstWriteTicks { get; private set; } = -1;

    /// <summary>Runs the command; throws when it does not exit with <paramref name="expectedExit"/>.</summary>
    public static CliSink Run(string[] args, int expectedExit = CliApp.ExitOk)
    {
        var sink = new CliSink { _start = Stopwatch.GetTimestamp() };
        var stdout = new StreamWriter(sink, new UTF8Encoding(false), 1 << 16) { AutoFlush = false };
        var console = new CliConsole(stdout, TextWriter.Null, TextReader.Null, IsOutputRedirected: true, IsInputRedirected: false);
        int exit = CliApp.RunAsync(args, console, CancellationToken.None).GetAwaiter().GetResult();
        stdout.Flush();
        if (exit != expectedExit) throw new InvalidOperationException($"loglens {string.Join(' ', args)} exited with {exit}");
        return sink;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (FirstWriteTicks < 0 && buffer.Length > 0) FirstWriteTicks = Stopwatch.GetTimestamp() - _start;
        Bytes += buffer.Length;
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => Bytes;
    public override long Position { get => Bytes; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
