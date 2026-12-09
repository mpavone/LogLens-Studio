using System.Text;
using MLogPad.Core.IO;

namespace MLogPad.Core.Documents;

public sealed record LogDocumentOptions
{
    public LockMode LockMode { get; init; } = LockMode.None;
    public Encoding? EncodingOverride { get; init; }
    public int FallbackCodePage { get; init; } = 1252;
    public int BlockSize { get; init; } = 65536;
    public long CacheBudgetBytes { get; init; } = 64L * 1024 * 1024;
    public int ScanBufferSize { get; init; } = 1 << 20;
    public bool MonitorChanges { get; init; } = true;      // Task 9
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(500);
}
