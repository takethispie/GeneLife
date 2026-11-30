namespace Genelife.Map.Generation.Settlement;

/// <summary>
/// A settlement's order in the central-place hierarchy
/// (<c>docs/research/world-generation/02-settlements-and-zoning/README.md</c> §3.2,
/// table "Rank | Population band | Radius | Min spacing to equal rank | Expected count").
///
/// <para>
/// Christaller's hierarchy predicts a spacing ratio of roughly 2.6 between consecutive
/// orders and a count ratio of about 3:1, so the ladder is geometric: each order is
/// placed on the map before the one below it, at a wider minimum spacing, and there are
/// roughly three of each order per one of the order above.
/// </para>
/// </summary>
public enum Rank : byte
{
    Hamlet = 0,
    Village = 1,
    Town = 2,
    City = 3,
    Metropolis = 4
}

/// <summary>The geometric ladder of <see cref="Rank"/> from §3.2.</summary>
public static class Ranks
{
    /// <summary>Ascending order — always iterated in this order, never a dictionary.</summary>
    public static readonly Rank[] All =
        [Rank.Hamlet, Rank.Village, Rank.Town, Rank.City, Rank.Metropolis];

    /// <summary>Descending order (top of the ladder first) — the placement order of §3.2.</summary>
    public static readonly Rank[] Descending =
        [Rank.Metropolis, Rank.City, Rank.Town, Rank.Village, Rank.Hamlet];

    /// <summary>Minimum radius of a settlement of this rank, in tiles (§3.2).</summary>
    public static int MinRadius(Rank rank) => rank switch
    {
        Rank.Hamlet => 25,
        Rank.Village => 70,
        Rank.Town => 220,
        Rank.City => 700,
        Rank.Metropolis => 1800,
        _ => 25
    };

    /// <summary>Maximum radius of a settlement of this rank, in tiles (§3.2).</summary>
    public static int MaxRadius(Rank rank) => rank switch
    {
        Rank.Hamlet => 45,
        Rank.Village => 130,
        Rank.Town => 420,
        Rank.City => 1400,
        Rank.Metropolis => 3000,
        _ => 45
    };

    /// <summary>Minimum centre spacing to an equal-or-higher rank, in tiles (§3.2).</summary>
    public static int MinSpacing(Rank rank) => rank switch
    {
        Rank.Hamlet => 1200,
        Rank.Village => 2200,
        Rank.Town => 4500,
        Rank.City => 11000,
        Rank.Metropolis => 24000,
        _ => 1200
    };

    /// <summary>
    /// Expected count per rank on a 16 km canvas (§3.2's "Expected count, 16k world" column,
    /// narrowed by <c>README.md</c> §10 to "1 primary city + 3–6 secondary towns + scattered
    /// hamlets"). Counts scale with <c>area^0.75</c>, never linearly, so the ladder is a target
    /// the siting loop tries to reach and may fall short of when spacing forbids it.
    /// </summary>
    public static int TargetCount(Rank rank) => rank switch
    {
        Rank.Hamlet => 60,
        Rank.Village => 18,
        Rank.Town => 6,
        Rank.City => 1,
        Rank.Metropolis => 0,
        _ => 0
    };

    public static string Name(Rank rank) => rank.ToString();
}
