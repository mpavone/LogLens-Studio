using System.Collections.Immutable;

namespace LogLens.Core.Folding;

/// <summary>What is collapsed in a folded view: an optional level, plus the nodes toggled against it, by opening line.
/// A node is collapsed when <c>(Level != null &amp;&amp; depth &gt;= Level) XOR Toggled.Contains(openingLine)</c>.
/// Immutable: every change makes a new state.</summary>
/// <param name="Level">Nodes at this depth or deeper are collapsed; null for no level.</param>
/// <param name="Toggled">Opening lines whose collapsed state is the opposite of what the level gives.</param>
public sealed record FoldState(int? Level, ImmutableHashSet<long> Toggled)
{
    /// <summary>Nothing collapsed.</summary>
    public static readonly FoldState None = new(null, ImmutableHashSet<long>.Empty);

    /// <summary>Nodes at this depth or deeper are collapsed; null for no level.</summary>
    public int? Level { get; init; } = Level is null or >= 0
        ? Level
        : throw new ArgumentOutOfRangeException(nameof(Level), Level, "A level is 0 or more.");

    /// <summary>Opening lines whose collapsed state is the opposite of what <see cref="Level"/> gives.</summary>
    public ImmutableHashSet<long> Toggled { get; init; } = Toggled ?? throw new ArgumentNullException(nameof(Toggled));

    /// <summary>Nothing is collapsed: no level and no toggled node.</summary>
    public bool IsEmpty => Level is null && Toggled.Count == 0;

    /// <summary>Whether the node opening on <paramref name="openingLine"/>, at <paramref name="depth"/>, is
    /// collapsed.</summary>
    public bool IsCollapsed(long openingLine, int depth)
    {
        bool byLevel = Level is int level && depth >= level;
        return Toggled.Count == 0 ? byLevel : byLevel ^ Toggled.Contains(openingLine);
    }

    /// <summary>The same state with the node opening on <paramref name="openingLine"/> flipped.</summary>
    public FoldState Toggle(long openingLine) =>
        this with { Toggled = Toggled.Contains(openingLine) ? Toggled.Remove(openingLine) : Toggled.Add(openingLine) };

    /// <summary>A state at <paramref name="level"/> (null: no level) with no toggled node.</summary>
    public FoldState WithLevel(int? level) => new(level, ImmutableHashSet<long>.Empty);
}
