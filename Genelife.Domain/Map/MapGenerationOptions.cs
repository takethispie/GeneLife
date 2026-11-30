namespace Genelife.Map;

public sealed record MapGenerationOptions
{
    public static readonly MapGenerationOptions Default = new();

    // Road pitch is derived from the largest footprint a lot must contain, so the
    // footprint sizing and the lot size move together (doc Part 1.3 / 5.1): a
    // footprint that fits no lot makes world generation throw. Lot interior is
    // (RoadSpacing - 1) tiles, so this leaves a 23x23 lot.
    public int RoadSpacing { get; init; } = BuildingFootprints.MaxDimension + 1;
    public int BlockPadding { get; init; } = 2;
    public float WaterFraction { get; init; } = 0.02f;
    public int MinLotTiles { get; init; } = 12;

    // Spatial zoning (docs/research/road-network-zoning.md §6.1). A lot's zone is
    // its position in a set of centre-distance rings — distance from the world
    // centre, jittered by the coarse hash so the ring edges are irregular — not a
    // quota over the lot index. The classes read from the core outwards:
    // Commercial / Civic / Education (downtown), then Mixed and Residential (the
    // settled middle), then Industrial and Wilderness at the edge. Park is
    // scattered independently by the hash. The per-class percentages are the
    // map's proportions, so a building kind always finds its lots.

    /// <summary>Edge, in tiles, of one coarse-hash district cell. The ring jitter
    /// is drawn per cell, so this sets how irregular a ring edge gets.</summary>
    public int ZoneCellSize { get; init; } = 1024;

    /// <summary>Percent of lots that become <see cref="MapZone.Park"/> — the large
    /// public parks, scattered anywhere on the hash, independent of ring.</summary>
    public int ParkPercent { get; init; } = 5;

    /// <summary>Percent of lots that become <see cref="MapZone.Commercial"/> — the
    /// innermost ring: offices and shops.</summary>
    public int CommercialPercent { get; init; } = 16;

    /// <summary>Percent of lots that become <see cref="MapZone.Civic"/> — the
    /// second ring: town halls and monuments.</summary>
    public int CivicPercent { get; init; } = 11;

    /// <summary>Percent of lots that become <see cref="MapZone.Education"/> — the
    /// third ring: schools and campuses.</summary>
    public int EducationPercent { get; init; } = 7;

    /// <summary>Percent of lots that become <see cref="MapZone.Mixed"/> — the
    /// fourth ring and the universal buildable fallback (any building kind may use
    /// one).</summary>
    public int MixedPercent { get; init; } = 16;

    /// <summary>Percent of lots that become <see cref="MapZone.Residential"/> — the
    /// broad settled middle.</summary>
    public int ResidentialPercent { get; init; } = 40;

    /// <summary>Percent of lots that become <see cref="MapZone.Industrial"/> — the
    /// outer works.</summary>
    public int IndustrialPercent { get; init; } = 6;

    /// <summary>Percent of lots that become <see cref="MapZone.Wilderness"/> — the
    /// outermost ring: the unbuilt nature the PO objected to losing.</summary>
    public int WildernessPercent { get; init; } = 4;

    /// <summary>Normalised centre distance, as a fraction of the half-extent, by
    /// which the coarse hash may push a lot across a ring boundary. 0 gives perfect
    /// concentric rings; ~0.15 reads as organic districts.</summary>
    public float RingJitter { get; init; } = 0.15f;

    // Tiered road network (docs/research/road-network-zoning.md §6.2-6.4). The road
    // region is a pure function of the coordinate — the same centre-distance bands
    // as the zoning rings, jittered by the coarse hash — and each band selects its
    // own road generator. The bulk of the settled area (Residential) keeps the
    // current lattice unchanged, which is why the RLE and the overview do not
    // regress. Every value below is part of the spec signature.

    /// <summary>Normalised centre distance below which the road region is the
    /// core: arterials, ring collectors and the dense local grid.</summary>
    public float CoreRadius { get; init; } = 0.38f;

    /// <summary>Normalised centre distance below which the road region is
    /// residential: the current lattice, unchanged.</summary>
    public float ResidentialRadius { get; init; } = 0.75f;

    /// <summary>Normalised centre distance below which the road region is
    /// industrial: a coarser lattice plus routing-driven links. Beyond it, nature.</summary>
    public float IndustrialRadius { get; init; } = 0.92f;

    /// <summary>Pitch multiplier for the industrial coarse lattice: 2 gives a grid
    /// at twice <see cref="RoadSpacing"/>.</summary>
    public int IndustrialSpacingMultiplier { get; init; } = 2;

    /// <summary>Number of arterials radiating from the centre to landmarks, and so
    /// the number of landmarks on the core boundary.</summary>
    public int ArterialCount { get; init; } = 8;

    /// <summary>Number of concentric ring collectors inside the core.</summary>
    public int CollectorRings { get; init; } = 2;

    /// <summary>Number of settlement anchors in each outer band (industrial and
    /// nature); neighbouring anchors are connected by routed lanes.</summary>
    public int OuterAnchorCount { get; init; } = 8;

    /// <summary>Cost multiplier the least-cost router pays per water tile it
    /// crosses — a lane bends around water and bridges it only when unavoidable.</summary>
    public float LaneWaterPenalty { get; init; } = 40f;
}
