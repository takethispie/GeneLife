namespace Genelife.Map;

/// <summary>
/// The structural class of a road segment, as recommended by
/// <c>docs/research/road-network-zoning.md</c> §6.3: a small hierarchy
/// (arterial → collector → local) plus the routing-driven links that connect
/// settlements across the sparse regions. The class is metadata — the tile
/// vocabulary (<see cref="TileFlags"/>) is unchanged, so every existing
/// <c>TileFlags</c> consumer keeps working.
/// </summary>
public enum RoadClass
{
    /// <summary>A boulevard radiating from the centre to a landmark (core).</summary>
    Arterial,

    /// <summary>A concentric distributor ring subdividing the core.</summary>
    Collector,

    /// <summary>A routing-driven link in the industrial / fringe band.</summary>
    IndustrialLink,

    /// <summary>A least-cost lane connecting neighbouring settlements in nature.</summary>
    NatureLane
}

/// <summary>
/// The coarse road region a coordinate belongs to — the "region lookup" of
/// <c>docs/research/road-network-zoning.md</c> §6.4, evaluated from the same
/// centre-distance bands the zoning card used, jittered by the coarse hash. It
/// selects <i>which</i> road generator runs at a coordinate; it draws nothing
/// itself. Deliberately separate from <see cref="MapZone"/> (the lot-zone
/// vocabulary): this card changes the road NETWORK, not the tile or lot
/// vocabulary.
/// </summary>
public enum MapRegion
{
    /// <summary>Core / commercial: arterials, ring collectors and the dense local grid.</summary>
    Core,

    /// <summary>Residential: the current lattice, unchanged, at <see cref="MapGenerationOptions.RoadSpacing"/>.</summary>
    Residential,

    /// <summary>Industrial / fringe: a coarser lattice plus a few routing-driven links.</summary>
    Industrial,

    /// <summary>Park / nature: no lattice, only least-cost routed lanes.</summary>
    Nature
}

/// <summary>
/// One straight, class-tagged road segment, in world tile coordinates. Segments
/// are stored as a compact list (a few hundred to a few thousand) generated once
/// per world and bucketed by chunk, so <c>Classify</c>'s "near a segment?" test
/// only ever consults the segments of the tile's own chunk (§6.4).
/// </summary>
public readonly record struct RoadSegment(int X1, int Y1, int X2, int Y2, RoadClass Class)
{
    public override string ToString() => $"{Class} ({X1},{Y1})->({X2},{Y2})";
}
