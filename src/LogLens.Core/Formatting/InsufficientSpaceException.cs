using LogLens.Core.Files;

namespace LogLens.Core.Formatting;

/// <summary>The formatted view was refused before anything was written: the estimated copy does not fit.</summary>
public sealed class InsufficientSpaceException(long neededBytes, long availableBytes)
    : IOException($"Not enough disk space for the formatted view: needs about {SizeText.Human(neededBytes)}, {SizeText.Human(availableBytes)} free")
{
    /// <summary>The estimated size of the copy.</summary>
    public long NeededBytes { get; } = neededBytes;

    /// <summary>The space the copy may use: free disk space, or the configured limit when that refused it.</summary>
    public long AvailableBytes { get; } = availableBytes;
}
