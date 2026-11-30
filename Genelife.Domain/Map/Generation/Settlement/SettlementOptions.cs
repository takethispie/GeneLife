namespace Genelife.Map.Generation.Settlement;

/// <summary>
/// Tuning for settlement siting (world-generation pass 6 of
/// <c>docs/research/world-generation/00-architecture.md</c> §3).
///
/// <para>
/// The defaults are the §3.1 suitability weights, re-anchored for the two rulings that
/// reach into siting: <c>README.md</c> §10.1 removes the coast, so the harbour term is
/// withdrawn and its weight is folded into the river-crossing term ("river crossings
/// become the strongest single attractor"), and the world is 16 km (§10), so the §3.2
/// count column is read at that extent.
/// </para>
/// </summary>
public sealed record SettlementOptions
{
    public static readonly SettlementOptions Default = new();

    // ── §3.1 suitability weights (redistributed for no-coast, README §10.1) ──
    public int FlatnessWeightPerMille { get; init; } = 300;
    public int FreshWaterWeightPerMille { get; init; } = 200;
    public int CrossingWeightPerMille { get; init; } = 300;
    public int BiomeWeightPerMille { get; init; } = 100;
    public int ResourceWeightPerMille { get; init; } = 100;
    public int DefensibilityWeightPerMille { get; init; } = 50;
    public int NoiseWeightPerMille { get; init; } = 150;

    /// <summary>SLEUTH's critical slope: above 21 % a tile cannot be urbanised, so flatness is 0 (§1.4).</summary>
    public int CriticalSlopePercent { get; init; } = 21;

    /// <summary>Water-distance falloff for the fresh-water term, in coarse cells (§3.1 "distance to river/lake").</summary>
    public int FreshWaterFalloffCells { get; init; } = 3;

    /// <summary>Flow accumulation (in cells) that counts as a fordable / bridgeable crossing — the river-size reference.</summary>
    public int CrossingFlowReferenceCells { get; init; } = 20000;

    // ── §3.2 placement ───────────────────────────────────────────────────────
    /// <summary>
    /// Hard separation belt multiplier: every pair of settlements is kept at least
    /// <c>HardSeparation × (r_a + r_b)</c> apart, so their rural bands interleave but their
    /// built-up areas never touch (§3.2, "settlements that touch" is pitfall #3).
    /// </summary>
    public int HardSeparationPercent { get; init; } = 220;

    /// <summary>
    /// The score floor (per mille of the best score) below which a candidate will not be
    /// accepted even if spacing allows — a settlement on worthless ground is worse than one
    /// fewer settlement.
    /// </summary>
    public int MinimumScorePerMilleOfBest { get; init; } = 120;
}
