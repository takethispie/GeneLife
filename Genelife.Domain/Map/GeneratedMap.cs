using Genelife.Map.Generation.Roads;

namespace Genelife.Map;

public sealed class GeneratedMap
{
    public required MapOptions Options { get; init; }
    public required TileGrid Tiles { get; init; }
    public required List<MapLot> Lots { get; init; }
    public required List<TileCoord> SpawnPoints { get; init; }
    public required string CanonicalSignature { get; init; }

    /// <summary>
    /// The tiered road network generated once for this world
    /// (<c>docs/research/road-network-zoning.md</c> §6.4): the class-tagged segment
    /// list and the region field. <see cref="Tiles"/> consults it (a segment tile is
    /// a road), and <see cref="ChunkTerrain"/> consults it to keep the overview
    /// raster O(1) while still accounting for segment roads.
    /// </summary>
    public RoadNetwork? RoadNetwork { get; init; }

    /// <summary>
    /// The pipeline's road network (world-generation pass 8): the graph and its band projection.
    /// This is the production road output; <see cref="RoadNetwork"/> is the legacy lattice and is
    /// null for a pipeline-generated world. <see cref="ChunkTerrain"/> reads this to keep the
    /// first overview O(chunks) instead of scanning every tile.
    /// </summary>
    public RoadNetworkModel? PipelineRoads { get; init; }

    /// <summary>
    /// The road pitch the classifier used: a tile on a road line is one where
    /// <c>x % RoadSpacing == 0</c> or <c>y % RoadSpacing == 0</c>. Carried here
    /// because it is a property of the generated terrain (the overview reports a
    /// "Road" terrain) and the effective value is <c>max(4, options.RoadSpacing)</c>,
    /// not the raw option.
    /// </summary>
    public int RoadSpacing { get; init; } = Math.Max(4, MapGenerationOptions.Default.RoadSpacing);

    /// <summary>
    /// The tile at a coordinate. Terrain is classified on demand (Rule 1), so
    /// this is the only supported way to read the generated world.
    /// </summary>
    public TileFlags FlagsAt(TileCoord tile) => Tiles[tile];
}
