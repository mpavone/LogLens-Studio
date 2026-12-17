using System.Globalization;

namespace LogLens.Cli.Tests.TestSupport;

/// <summary>
/// Wall-clock bounds of timing tests. A test states the spec's target (e.g. 200 ms); the bound it asserts is that
/// target times <see cref="Scale"/>, read from <c>LOGLENS_TEST_TIME_SCALE</c> (default 5), so that a loaded machine
/// running the suite in parallel does not fail it while a real regression (orders of magnitude) still does. Set the
/// variable to 1 to check the target itself on an idle machine. (Same as the Core tests' helper.)
/// </summary>
internal static class TimeBudget
{
    public const string ScaleVariable = "LOGLENS_TEST_TIME_SCALE";

    public const double DefaultScale = 5;

    public static double Scale { get; } = ReadScale();

    /// <summary>The bound for a target of <paramref name="targetMs"/> milliseconds.</summary>
    public static long Ms(long targetMs) => (long)Math.Ceiling(targetMs * Scale);

    private static double ReadScale() =>
        double.TryParse(Environment.GetEnvironmentVariable(ScaleVariable), NumberStyles.Float, CultureInfo.InvariantCulture,
            out double scale) && scale > 0
            ? scale
            : DefaultScale;
}
