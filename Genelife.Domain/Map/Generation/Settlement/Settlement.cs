namespace Genelife.Map.Generation.Settlement;

/// <summary>
/// The siting context a settlement grew from, chosen from which terms dominated its
/// suitability score (<c>docs/research/world-generation/02-settlements-and-zoning/README.md</c>
/// §3.3). The archetype selects the per-class weight vector of §2, mirroring
/// Groenewegen's per-archetype weighting.
/// </summary>
public enum SettlementArchetype : byte
{
    /// <summary>Sited for a river ford, bridging point or confluence — the strongest inland attractor.</summary>
    Riverside = 0,

    /// <summary>Sited for a hilltop, spur or meander neck (the defensibility term).</summary>
    Hilltop = 1,

    /// <summary>Sited on a resource body (bare rock / ore) — the mining town.</summary>
    Mining = 2,

    /// <summary>Sited where two corridors cross and neither dominates.</summary>
    Crossroads = 3,

    /// <summary>The planned top-order centre: regular, grown, deliberately placed.</summary>
    Planned = 4
}

/// <summary>
/// One nucleus of a settlement — a satellite centre offset from the main one
/// (§3.3, Harris–Ullman multiple nuclei). Offsets are in tiles from the settlement
/// centre; <see cref="Weight"/> is the nucleus's relative density contribution.
/// </summary>
public readonly record struct Nucleus(int OffsetX, int OffsetY, float Weight);

/// <summary>
/// One settlement: an explicit record (§3.3), not a point on a grid. It carries the
/// footprint descriptor that stops the built-up area being a disc — <see cref="Aspect"/>
/// and <see cref="Angle"/> elongate it along the valley / river / corridor, and
/// <see cref="Nuclei"/> make it polycentric.
/// </summary>
public sealed record Settlement(
    int X,
    int Y,
    Rank Rank,
    float Radius,
    float Aspect,
    float Angle,
    Nucleus[] Nuclei,
    SettlementArchetype Archetype)
{
    /// <summary>The built-up extent used for the §3.2 hard separation belt, in tiles.</summary>
    public float Belt => 2.2f * Radius;
}
