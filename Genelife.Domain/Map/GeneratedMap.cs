using Genelife.Map.Generation.Palette;
using Genelife.Map.Generation.Roads;
using Genelife.Map.Store;

namespace Genelife.Map;

public sealed class GeneratedMap
{
    public required MapOptions Options { get; init; }
    /// <summary>
    /// The world's per-tile <b>surface</b>: the rasterised terrain with the road model composed in.
    /// On a pipeline world <see cref="MapGenerator.RenderChunk"/> ORs <see cref="TileFlags.Road"/>
    /// into the raster flags from the pass-8 road layer, so a road tile reads <c>Land|Road</c> (or
    /// <c>Water|Road</c> on a bridge) — the network IS in this grid, not only in
    /// <see cref="PipelineRoads"/>. Every tile-serialising read (<c>GET /api/map/chunks</c>, the
    /// whole-map snapshot, the golden digests) therefore ships the roads, and
    /// <see cref="ChunkTerrain"/>'s rectangle overview agrees with it.
    /// </summary>
    public required TileGrid Tiles { get; init; }
    public required List<MapLot> Lots { get; init; }
    public required List<TileCoord> SpawnPoints { get; init; }
    public required string CanonicalSignature { get; init; }

    /// <summary>
    /// The tiered road network generated once for this world
    /// (<c>docs/archive/road-network-zoning.md</c> §6.4): the class-tagged segment
    /// list and the region field. <see cref="Tiles"/> consults it (a segment tile is
    /// a road), and <see cref="ChunkTerrain"/> consults it to keep the overview
    /// raster O(1) while still accounting for segment roads.
    /// </summary>
    public RoadNetwork? RoadNetwork { get; init; }

    /// <summary>
    /// The pipeline's road network (world-generation pass 8): the graph and its band projection.
    /// This is the production road output; <see cref="RoadNetwork"/> is the legacy lattice and is
    /// null for a pipeline-generated world. <see cref="MapGenerator.RenderChunk"/> projects it into
    /// <see cref="Tiles"/> (so <see cref="FlagsAt"/> already carries the roads), and
    /// <see cref="ChunkTerrain"/> reads it to keep the first overview O(chunks) instead of scanning
    /// every tile.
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
    /// The tile at a coordinate, WITH every flag the surface carries — including
    /// <see cref="TileFlags.Road"/> on a pipeline world, because <see cref="MapGenerator.RenderChunk"/>
    /// composes the pass-8 road layer into <see cref="Tiles"/>.
    ///
    /// <para>
    /// A reader that needs "terrain but not roads" has to mask the bit off explicitly. A reader
    /// that assumes this is terrain-only sees a road-free world while <see cref="PipelineRoads"/>
    /// still holds a town — and nothing throws, which is the trap this comment exists to stop.
    /// Measured on world <c>4F7ED00A…</c> over the town window
    /// (-7360,4160)..(-6849,4671): 23,693 road tiles, 9.04% of the rect, exactly the generator's
    /// own road count. <c>MapChunkTileContractTests</c> pins that equality.
    /// </para>
    /// </summary>
    public TileFlags FlagsAt(TileCoord tile) => Tiles[tile];

    /// <summary>
    /// The world's per-tile <b>land use</b>, as the generator's own palette fill — the ground
    /// colour the visual target's ~50-fill map is drawn with. Non-null for every world this
    /// generator produces (the zone is pass 7's argmax land use; the biome and material come
    /// from the terrain model), and read O(1) per tile by the API's land-use raster
    /// (<c>GET /api/map/landuse</c>) so the server never re-derives the palette on the wire.
    ///
    /// <para>
    /// It is a view over models the world already owns — for a product world those are
    /// retained by the chunk renderer anyway — so it holds no per-tile array and adds no
    /// generation cost. <c>null</c> only for a world built without a land-use model, which the
    /// current generator never produces.
    /// </para>
    /// </summary>
    public LandUseField? LandUse { get; init; }

    /// <summary>
    /// The world's <b>chunk store</b> (P1 of <c>docs/plans/worldgen-rewrite/README.md</c> §4): the base
    /// chunk render ⨁ the append-only journal of tile deltas, with baked records once a chunk is
    /// compacted. <see cref="Tiles"/> is a view over it, so this is the same tiles — and the one place a
    /// future mutation command, the per-chunk revisions (<see cref="Store.ChunkStore.RevisionOf"/>) and
    /// the save format reach.
    ///
    /// <para>
    /// Non-null for every world this generator produces (both the legacy classifier and the pipeline run
    /// through it). It is <c>null</c> only for a world restored from bytes, whose terrain arrives as an
    /// already-materialised array and whose persistence policy is P4's business, not P1's.
    /// </para>
    /// </summary>
    public ChunkStore? ChunkStore { get; init; }
}
