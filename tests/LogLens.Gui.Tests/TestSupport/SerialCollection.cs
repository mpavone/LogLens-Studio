namespace LogLens.Gui.Tests.TestSupport;

/// <summary>Tests that measure wall-clock time, and tests whose heavy background work (formatting a million records)
/// would starve them: they run one at a time, after the parallel collections, so a timing budget is not spent waiting
/// for another test's thread-pool work.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SerialCollection
{
    public const string Name = "Serial (timing and heavy tests)";
}
