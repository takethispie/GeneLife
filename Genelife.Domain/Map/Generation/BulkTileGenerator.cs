using Genelife.Map.Generation.Raster;

namespace Genelife.Map.Generation;

/// <summary>
/// The generation pass pipeline, run <b>once</b> per world at creation, into one dense
/// <see cref="TileFlags"/> plane.
///
/// <para>
/// <b>Why this exists</b> (ticket <c>docs/tickets/0006-bulk-map-generation-at-creation.md</c>):
/// the pipeline used to be executed <i>per chunk on read</i> — a 64×64 render inside the
/// chunk request, under the engine's world write lock, re-executed from scratch for every
/// chunk a client asked for. That is the cost this replaces: generation is one world-scale
/// run at creation, the tiles are held dense in memory, and a read is an array index.
/// </para>
///
/// <para>
/// <b>Band geometry.</b> One <see cref="ChunkLayers"/> set for the whole world is
/// <c>1 byte/tile/layer</c> and the pipeline writes five layers
/// (<see cref="LayerIds.TerrainBiome"/>, <see cref="LayerIds.SettlementId"/>,
/// <see cref="LayerIds.Zone"/>, <see cref="LayerIds.Road"/>, <see cref="LayerIds.RasterTiles"/>),
/// and the rasteriser pass allocates a <see cref="RasterWorld"/> plus a
/// <see cref="RasterMask"/> over its own working region on top of that — so a whole-world
/// run would be <c>(5 + 24) bytes/tile</c> of working set (~7.4 GB at 16 000², ~30 GB at
/// 32 000²), while the result is only <c>1 byte/tile</c>. The run is therefore cut into
/// <b>full-width row bands</b> of <see cref="DefaultBandTiles"/> rows. Each band is
/// expanded by <see cref="OverlapTiles"/> rows above and below (clipped to the world),
/// generated as one pipeline execution, and only its own rows are copied into the plane;
/// the overlap is the discardable margin the passes need to read their neighbourhood.
/// Bands write disjoint rows of the destination, so the band set runs concurrently.
/// </para>
///
/// <para>
/// <b>Memory cap.</b> One band's working set is
/// <see cref="WorkingBytesPerTile"/> bytes/tile over (band + 2 × overlap) × width — about
/// 21.5 MB at the product width and the default band. The number of bands run at once is
/// capped so their working sets together fit <see cref="BandMemoryBudgetBytes"/> (1 GiB),
/// and never exceed <see cref="MaxConcurrentBands"/> or the machine's processor count. The
/// world plane itself (1 byte/tile: 256 MB at 16 000², 1.02 GB at 32 000²) is allocated
/// once and is not part of the band budget; the two together are the creation-time peak.
/// </para>
///
/// <para>
/// <b>Determinism.</b> Every pass in the pipeline is a pure function of the
/// <see cref="PassContext"/> and the tile's own coordinate (<see cref="IChunkPass.ReadRadius"/>
/// is 0 for all five), and the rasteriser pass expands its own working region by
/// <c>CleanupWindowTiles + ShoreBandTiles + 2</c> and copies only its owned rectangle, so a
/// tile's value is the same whichever band contains it. The band overlap is the belt to that
/// brace: it is at least the widest declared <see cref="IChunkPass.ReadRadius"/> and at least
/// that rasteriser margin, so a pass that starts reading neighbours later still gets them
/// from the band instead of silently reading the world edge. The pipeline's step order,
/// salts and versions are untouched, so the world a given spec generates is the same world
/// as before by construction (it is not proven by a gate — see the ticket).
/// </para>
///
/// <para>
/// <b>Thread-safety.</b> Each band owns its own <see cref="ChunkLayers"/>, so the only
/// shared state is the read-only <see cref="PassContext"/> and its models
/// (<see cref="Terrain.TerrainModel"/>, <see cref="Settlement.SettlementSitingModel"/>,
/// <see cref="Zoning.LandUseModel"/>, <see cref="Roads.RoadNetworkModel"/>,
/// <see cref="RasteriserPlan"/>), which are built once and never mutated after construction.
/// </para>
/// </summary>
public static class BulkTileGenerator
{
    /// <summary>
    /// Rows per band. 256 rows at the product width is 4.1e6 tiles per band — small enough
    /// that a handful of concurrent bands stay inside <see cref="BandMemoryBudgetBytes"/>,
    /// large enough that the per-band overlap and the pass loop overhead are noise.
    /// </summary>
    public const int DefaultBandTiles = 256;

    /// <summary>
    /// The working-set budget the concurrent bands may share. The world plane is separate:
    /// see the class summary for the two together.
    /// </summary>
    public const long BandMemoryBudgetBytes = 1L << 30;

    /// <summary>Hard ceiling on concurrent bands, whatever the budget and the core count.</summary>
    public const int MaxConcurrentBands = 8;

    /// <summary>
    /// Working set actually observed per tile of a band, rounded up: the five pipeline layers
    /// (5 B), the rasteriser's <see cref="RasterWorld"/> (18 B), its <see cref="RasterMask"/>
    /// (5 B) and its shore mask (1 B) — 29 B, plus headroom. Used only to decide how many
    /// bands may run at once; it is a cap, not a measurement.
    /// </summary>
    public const int WorkingBytesPerTile = 40;

    /// <summary>
    /// The overlap a band needs beyond its own rows, in tiles: the wider of the pipeline's
    /// declared read radius and the rasteriser pass's internal margin
    /// (<see cref="RasteriserOptions.CleanupWindowTiles"/> + <see cref="RasteriserOptions.ShoreBandTiles"/>
    /// + 2). A world without a raster plan needs no raster margin.
    /// </summary>
    public static int OverlapTiles(PassPipeline pipeline, PassContext context)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(context);

        var rasterMargin = context.Raster is null
            ? 0
            : context.Raster.Options.CleanupWindowTiles + context.Raster.Options.ShoreBandTiles + 2;

        return Math.Max(pipeline.DeclaredReadRadius, rasterMargin);
    }

    /// <summary>Full-width row bands needed to cover <paramref name="height"/> rows.</summary>
    public static int BandCount(int height, int bandTiles) =>
        height <= 0 ? 0 : (height + bandTiles - 1) / bandTiles;

    /// <summary>How many bands <see cref="Generate"/> runs at once; also the memory cap's denominator.</summary>
    public static int Concurrency(int width, int bandTiles, int overlap, long memoryBudgetBytes, int bandCount)
    {
        var paddedRows = (long)bandTiles + (2L * overlap);
        var perBandBytes = Math.Max(1L, paddedRows * width * WorkingBytesPerTile);
        var byBudget = (int)Math.Clamp(memoryBudgetBytes / perBandBytes, 1, MaxConcurrentBands);
        var byCores = Math.Max(1, Environment.ProcessorCount);
        return Math.Max(1, Math.Min(Math.Min(byBudget, byCores), Math.Max(1, bandCount)));
    }

    /// <summary>
    /// Runs the pipeline over the whole world once and returns its dense tile plane:
    /// row-major over <see cref="PassContext.Bounds"/>, exactly the order
    /// <see cref="TileGrid"/> and the chunk protocol index by. The tile contract is the one
    /// <c>MapGenerator</c> used to apply per chunk — the rasteriser's ground with the pass-8
    /// road layer ORed in, so a road tile reads <see cref="TileFlags.Road"/> on its ground
    /// (<c>Land|Road</c>, or <c>Water|Road</c> on a bridge) — see <see cref="Compose"/>.
    /// </summary>
    public static TileFlags[] Generate(
        PassPipeline pipeline,
        PassContext context,
        int bandTiles = DefaultBandTiles,
        long memoryBudgetBytes = BandMemoryBudgetBytes)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(context);

        var bounds = context.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(context), bounds, "A world needs a non-empty tile region.");

        if (bandTiles <= 0)
            throw new ArgumentOutOfRangeException(nameof(bandTiles), bandTiles, "A band is a positive number of rows.");

        var plane = new TileFlags[bounds.Area];
        var bands = BandCount(bounds.Height, bandTiles);
        var overlap = OverlapTiles(pipeline, context);
        var concurrency = Concurrency(bounds.Width, bandTiles, overlap, memoryBudgetBytes, bands);

        // Bands write disjoint rows, so no two of them ever touch the same element of `plane`;
        // the loop is a pure function of the band index. A deterministic world does not need a
        // deterministic execution ORDER — every value is decided by its coordinate and the
        // world models, which is what makes the concurrency safe.
        Parallel.For(
            0,
            bands,
            new ParallelOptions { MaxDegreeOfParallelism = concurrency },
            band => ExecuteBand(pipeline, context, band, bandTiles, overlap, plane));

        return plane;
    }

    /// <summary>
    /// Generates one band into <paramref name="plane"/>: the band's own rows
    /// <c>[band * bandTiles, …]</c> of the world, with the overlap margin generated and
    /// thrown away.
    /// </summary>
    private static void ExecuteBand(
        PassPipeline pipeline,
        PassContext context,
        int band,
        int bandTiles,
        int overlap,
        TileFlags[] plane)
    {
        var world = context.Bounds;
        var ownMinY = world.MinY + (band * bandTiles);
        var ownMaxY = Math.Min(ownMinY + bandTiles - 1, world.MaxY);

        var padded = new MapBounds(
            world.MinX,
            Math.Max(world.MinY, ownMinY - overlap),
            world.MaxX,
            Math.Min(world.MaxY, ownMaxY + overlap));

        // halo 0: the band IS the padded region, and the overlap is cropped by the copy below
        // rather than by ChunkLayers.CropTo. One execution per band.
        var layers = pipeline.Execute(context, padded, halo: 0);
        var raster = layers.Read(LayerIds.RasterTiles);
        var road = layers.Read(LayerIds.Road);

        for (var y = ownMinY; y <= ownMaxY; y++)
        {
            var row = (y - world.MinY) * world.Width;
            for (var x = world.MinX; x <= world.MaxX; x++)
                plane[row + (x - world.MinX)] = Compose(raster[x, y], road[x, y]);
        }
    }

    /// <summary>
    /// <b>The one place the pipeline's roads enter the tile contract.</b> The rasteriser pass
    /// deliberately stamps no roads (it writes ground only), so without this composition a
    /// reader — <c>GeneratedMap.FlagsAt</c>, and therefore <c>GET /api/map/chunks</c>, the
    /// whole-map snapshot and the golden digests — would report open country everywhere while
    /// <c>GeneratedMap.PipelineRoads</c> still holds the network. Nothing throws: the overview
    /// keeps showing a town and the chunk API answers <c>Road 0</c>. Measured on world
    /// <c>4F7ED00A…</c> (8x8-chunk town window, 262,144 tiles): 23,693 road tiles = 9.04%,
    /// exactly the generator's road count; break this line and both numbers become 0.
    /// <c>MapChunkTileContractTests</c> fails if it is ever removed.
    /// </summary>
    private static TileFlags Compose(byte ground, byte road) =>
        road == 0 ? (TileFlags)ground : (TileFlags)ground | TileFlags.Road;
}
