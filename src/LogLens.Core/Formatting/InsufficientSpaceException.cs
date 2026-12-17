using LogLens.Core.Files;

namespace LogLens.Core.Formatting;

/// <summary>The formatted view was refused before anything was written: the estimated copy does not fit in the free
/// disk space (keeping the margin), or exceeds the limit set in settings (<see cref="LimitBytes"/> &gt; 0).</summary>
public sealed class InsufficientSpaceException : IOException
{
    /// <summary>Refused for lack of free disk space.</summary>
    public InsufficientSpaceException(long neededBytes, long availableBytes)
        : this(neededBytes, availableBytes, 0,
            $"Not enough disk space for the formatted view: needs about {SizeText.Human(neededBytes)}, {SizeText.Human(availableBytes)} free")
    {
    }

    private InsufficientSpaceException(long neededBytes, long availableBytes, long limitBytes, string message)
        : base(message)
    {
        NeededBytes = neededBytes;
        AvailableBytes = availableBytes;
        LimitBytes = limitBytes;
    }

    /// <summary>Refused because the estimate exceeds the configured limit.</summary>
    public static InsufficientSpaceException OverLimit(long neededBytes, long availableBytes, long limitBytes) =>
        new(neededBytes, availableBytes, limitBytes,
            $"Formatted view needs about {SizeText.Human(neededBytes)}, more than the {SizeText.Human(limitBytes)} limit set in settings");

    /// <summary>The estimated size of the copy.</summary>
    public long NeededBytes { get; }

    /// <summary>The free space on the cache directory's disk.</summary>
    public long AvailableBytes { get; }

    /// <summary>The limit set in settings that refused the copy; 0 when free space refused it.</summary>
    public long LimitBytes { get; }

    /// <summary>The limit set in settings refused the copy, not the free space.</summary>
    public bool IsOverLimit => LimitBytes > 0;
}
