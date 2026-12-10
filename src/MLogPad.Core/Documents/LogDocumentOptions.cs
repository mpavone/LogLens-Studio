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

    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> for unusable values.</summary>
    public void Validate()
    {
        if (BlockSize < 4096) throw new ArgumentOutOfRangeException(nameof(BlockSize), BlockSize, "BlockSize must be at least 4096.");
        if (ScanBufferSize < 4096) throw new ArgumentOutOfRangeException(nameof(ScanBufferSize), ScanBufferSize, "ScanBufferSize must be at least 4096.");
        if (CacheBudgetBytes < BlockSize) throw new ArgumentOutOfRangeException(nameof(CacheBudgetBytes), CacheBudgetBytes, "CacheBudgetBytes must be at least BlockSize.");
        if (PollInterval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(PollInterval), PollInterval, "PollInterval must be positive.");
        if (!Enum.IsDefined(LockMode)) throw new ArgumentOutOfRangeException(nameof(LockMode), LockMode, "Undefined lock mode.");
    }
}
