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
}
