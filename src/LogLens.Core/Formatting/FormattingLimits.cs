namespace LogLens.Core.Formatting;

/// <summary>
/// Disk-space rules of a formatted copy. The copy is estimated at <see cref="EstimateFactor"/> × the source size; it is
/// refused when free space minus the estimate is below <see cref="MarginBytes"/>, or when the estimate exceeds
/// <see cref="MaxTempBytes"/> (0 = no limit besides free space).
/// </summary>
public sealed record FormattingLimits(long MaxTempBytes = 0, long MarginBytes = 1L << 30, int EstimateFactor = 3);
