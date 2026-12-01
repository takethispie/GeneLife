using Genelife.Map.Generation.Terrain;

using Genelife.Map.Generation.Raster;
using Genelife.Map.Generation.Roads;
using Genelife.Map.Generation.Settlement;
using Genelife.Map.Generation.Zoning;

namespace Genelife.Map.Generation;

/// <summary>
/// One narrow, ordered step of world generation.
///
/// <para>
/// The contract (from
/// <c>docs/research/world-generation/04-minecraft-style-pipeline/README.md</c>
/// §3.2, §3.5) is small on purpose:
/// </para>
/// <list type="bullet">
/// <item><description><b>Pure.</b> <see cref="Apply"/> is a function of the
/// <see cref="PassContext"/> and the chunk's own layers only — no clock, no
/// ambient culture, no <c>System.Random</c>, no dictionary enumeration order.</description></item>
/// <item><description><b>Owner-only writes.</b> The only writable surface is the
/// chunk's own layer buffer; <see cref="ChunkBuffer"/> rejects any other
/// coordinate.</description></item>
/// <item><description><b>Declared order.</b> Passes run in strictly ascending
/// <see cref="Id"/> order, so each pass can only depend on passes below it.</description></item>
/// <item><description><b>Versioned.</b> <see cref="Version"/> belongs in the cache
/// key: bump it whenever the pass's output for the same inputs changes.</description></item>
/// </list>
/// </summary>
public interface IChunkPass
{
    /// <summary>This pass's identity and ordering key.</summary>
    PassId Id { get; }

    /// <summary>
    /// Bump when this pass's output changes for the same inputs. Versions are
    /// cached with layers; re-using a version after changing behaviour silently
    /// serves stale chunks.
    /// </summary>
    int Version { get; }

    /// <summary>
    /// How many tiles outside the chunk this pass reads from previous layers, in
    /// tiles. Zero for any pass that reads only geometry or its own chunk.
    /// </summary>
    int ReadRadius { get; }

    /// <summary>The layer this pass writes.</summary>
    LayerId Output { get; }

    /// <summary>
    /// Run the pass over one chunk, writing only <see cref="Output"/>.
    /// </summary>
    void Apply(PassContext context, ChunkLayers layers);
}

/// <summary>
/// The per-chunk set of layers a pass may read and write during one execution.
///
/// <para>
/// Lookups are by <see cref="LayerId"/> only; the backing dictionary is never
/// enumerated, so no step's output can depend on insertion or hash order
/// (<c>04-minecraft-style-pipeline</c> §6.3).
/// </para>
/// </summary>
public sealed class ChunkLayers
{
    private readonly Dictionary<LayerId, ChunkBuffer> layers = new();

    public ChunkLayers(MapBounds bounds) => Bounds = bounds;

    /// <summary>The tile region shared by every layer of this chunk.</summary>
    public MapBounds Bounds { get; }

    /// <summary>
    /// The writable buffer for a layer, created on first use. A pass calls this
    /// for its own <see cref="IChunkPass.Output"/> and for nothing else.
    /// </summary>
    public ChunkBuffer GetOrAdd(LayerId layer)
    {
        if (!layers.TryGetValue(layer, out var buffer))
        {
            buffer = new ChunkBuffer(layer, Bounds);
            layers[layer] = buffer;
        }

        return buffer;
    }

    /// <summary>
    /// Reads a layer produced by an earlier pass in this chunk. Throws when the
    /// layer was never produced — a pass must not silently read an empty layer
    /// whose producer has not run yet.
    /// </summary>
    public ChunkBuffer Read(LayerId layer) =>
        layers.TryGetValue(layer, out var buffer)
            ? buffer
            : throw new InvalidOperationException(
                $"Layer {layer} has not been produced for chunk {Bounds}. Passes may only read layers written by earlier passes.");

    public bool TryGet(LayerId layer, out ChunkBuffer buffer) => layers.TryGetValue(layer, out buffer!);
}

/// <summary>
/// Everything a pass may see besides its own chunk layers.
///
/// <para>
/// The context is the world's immutable inputs — the seed, the bounds, the
/// generation options and the world-scale geometry (water, road network) — plus
/// the positional hash, which is a pure function of the coordinate. It carries
/// no mutable world state, so a pass cannot reach into a neighbour chunk through
/// it (<c>04-minecraft-style-pipeline</c> §3.2, §5.2).
/// </para>
/// </summary>
public sealed class PassContext
{
    private PassContext()
    {
    }

    public required MapOptions Options { get; init; }

    public required MapGenerationOptions Generation { get; init; }

    public required MapBounds Bounds { get; init; }

    /// <summary>The world seed as an unsigned 64-bit value for the PRNG.</summary>
    public required ulong Seed { get; init; }

    /// <summary>Water as a per-coordinate predicate (Part of the generator's terrain, not a mutable field).</summary>
    internal WaterField Water { get; init; }

    /// <summary>The tiered road network, generated once for the world.</summary>
    public RoadNetwork? Network { get; init; }

    /// <summary>
    /// The coarse terrain model (world-generation passes 1–5), when this context is
    /// a terrain world. Null for the legacy <see cref="ForMap"/> context, so the
    /// pinned classifier pass and its golden digests are untouched by this pass.
    /// </summary>
    public TerrainModel? Terrain { get; init; }

    /// <summary>
    /// The settlement layer (world-generation pass 6), when this context is a zoned world. Null for the
    /// terrain-only and legacy contexts, so those are untouched by this stream.
    /// </summary>
    public SettlementSitingModel? Settlements { get; init; }

    /// <summary>
    /// The land-use model (world-generation pass 7) — the argmax of the independent per-class score
    /// fields. Null unless this context is a zoned world.
    /// </summary>
    public LandUseModel? LandUse { get; init; }

    /// <summary>
    /// The road-network model (world-generation pass 8, <c>03-roads-rectilinear</c>) — the road graph
    /// and its band projection, grown over the land-use density field. Null unless this context is a
    /// road world (see <see cref="ForRoadWorld"/>).
    /// </summary>
    public RoadNetworkModel? Roads { get; init; }

    /// <summary>
    /// The rasteriser plan (world-generation pass 9): the river geometry after the
    /// first smoothing stage plus the lake cells. Null unless this context is a
    /// raster world.
    /// </summary>
    public RasteriserPlan? Raster { get; init; }

    /// <summary>
    /// Positional draw for this world: <c>Hash(seed, pass, purpose, x, y)</c>.
    /// Use it for every per-tile decision; never advance a stream inside a pass.
    /// </summary>
    public ulong Random(PassId pass, ushort purpose, int x, int y) =>
        WorldRandom.Positional(Seed, pass, purpose, x, y);

    /// <summary>
    /// Builds the context for one world exactly the way <see cref="MapGenerator"/>
    /// always has: water first, then the road network over the water predicate.
    /// The single construction path is what keeps the pass pipeline and the
    /// lazy tile grid on the same world.
    /// </summary>
    public static PassContext ForMap(MapOptions options, MapGenerationOptions? generationOptions = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        generationOptions ??= MapGenerationOptions.Default;

        var bounds = options.Bounds;
        var water = new WaterField(bounds, generationOptions, options.Seed);
        var network = RoadNetwork.Build(
            options,
            generationOptions,
            (x, y) => water.IsWater(new TileCoord(x, y)));

        return new PassContext
        {
            Options = options,
            Generation = generationOptions,
            Bounds = bounds,
            Seed = unchecked((ulong)(uint)options.Seed),
            Water = water,
            Network = network
        };
    }

    /// <summary>
    /// Builds the context for a terrain world: the coarse model of passes 1–5 is
    /// solved once here and sampled per tile by the chunk tier. The legacy water
    /// predicate and road network are deliberately absent — water and roads in a
    /// terrain world come from the model, not from the old speckle and lattice.
    /// </summary>
    public static PassContext ForTerrainWorld(
        MapOptions options,
        MapGenerationOptions? generationOptions = null,
        TerrainOptions? terrainOptions = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        generationOptions ??= MapGenerationOptions.Default;

        var bounds = options.Bounds;
        var seed = unchecked((ulong)(uint)options.Seed);
        var terrain = TerrainModelBuilder.Build(bounds, seed, terrainOptions);

        return new PassContext
        {
            Options = options,
            Generation = generationOptions,
            Bounds = bounds,
            Seed = seed,
            Water = new WaterField(bounds, new MapGenerationOptions { WaterFraction = 0f, RoadSpacing = generationOptions.RoadSpacing }, options.Seed),
            Network = null,
            Terrain = terrain
        };
    }

    /// <summary>
    /// Builds the context for a <b>zoned</b> terrain world: the coarse model (passes 1–5) is solved,
    /// then settlement siting (pass 6) and the per-class argmax land use (pass 7). This is the world the
    /// <c>02-settlements-and-zoning</c> stream is judged on — <b>roads (pass 8) are deliberately
    /// absent</b>, so the zoning reads on its own.
    /// </summary>
    public static PassContext ForZonedWorld(
        MapOptions options,
        MapGenerationOptions? generationOptions = null,
        TerrainOptions? terrainOptions = null,
        SettlementOptions? settlementOptions = null,
        ZoneOptions? zoneOptions = null)
    {
        var context = ForTerrainWorld(options, generationOptions, terrainOptions);
        var terrain = context.Terrain!;

        var settlements = SettlementSitingBuilder.Build(terrain, context.Seed, settlementOptions);
        var landUse = LandUseBuilder.Build(settlements, context.Seed, zoneOptions);

        return new PassContext
        {
            Options = context.Options,
            Generation = context.Generation,
            Bounds = context.Bounds,
            Seed = context.Seed,
            Water = context.Water,
            Network = null,
            Terrain = terrain,
            Settlements = settlements,
            LandUse = landUse
        };
    }

    /// <summary>
    /// Builds the context for a <b>road</b> world: the zoned world (passes 1–7) plus the road network
    /// (pass 8) grown over the land-use density field and the settlements. This is the world the
    /// <c>03-roads-rectilinear</c> stream is judged on: cardinal-only, even widths, the 2-tile floor,
    /// two-carriageway boulevards and the five junction invariants.
    /// </summary>
    public static PassContext ForRoadWorld(
        MapOptions options,
        MapGenerationOptions? generationOptions = null,
        TerrainOptions? terrainOptions = null,
        SettlementOptions? settlementOptions = null,
        ZoneOptions? zoneOptions = null,
        RoadOptions? roadOptions = null)
    {
        var context = ForZonedWorld(options, generationOptions, terrainOptions, settlementOptions, zoneOptions);
        var landUse = context.LandUse!;
        var roads = RoadNetworkBuilder.Build(landUse, context.Seed, roadOptions);

        return new PassContext
        {
            Options = context.Options,
            Generation = context.Generation,
            Bounds = context.Bounds,
            Seed = context.Seed,
            Water = context.Water,
            Network = null,
            Terrain = context.Terrain,
            Settlements = context.Settlements,
            LandUse = landUse,
            Roads = roads
        };
    }

    /// <summary>
    /// Builds the context for the production generator: the zoned world, the road network and the
    /// rasteriser plan together, so one <see cref="PassPipeline"/> can run all five world-generation
    /// passes (terrain, settlement siting, land use, roads, raster).
    ///
    /// <para>
    /// This is the only production call site for the pipeline. The legacy <see cref="Network"/> is
    /// deliberately left null: the pipeline's road output is <see cref="Roads"/>, and the two are
    /// different models with different geometry.
    /// </para>
    /// </summary>
    public static PassContext ForProductWorld(
        MapOptions options,
        MapGenerationOptions? generationOptions = null,
        TerrainOptions? terrainOptions = null,
        SettlementOptions? settlementOptions = null,
        ZoneOptions? zoneOptions = null,
        RoadOptions? roadOptions = null,
        RasteriserOptions? rasteriserOptions = null)
    {
        var zoned = ForZonedWorld(options, generationOptions, terrainOptions, settlementOptions, zoneOptions);
        var roads = RoadNetworkBuilder.Build(zoned.LandUse!, zoned.Seed, roadOptions);
        var raster = RasteriserPlan.Build(zoned.Terrain!, rasteriserOptions);

        return new PassContext
        {
            Options = zoned.Options,
            Generation = zoned.Generation,
            Bounds = zoned.Bounds,
            Seed = zoned.Seed,
            Water = zoned.Water,
            Network = null,
            Terrain = zoned.Terrain,
            Settlements = zoned.Settlements,
            LandUse = zoned.LandUse,
            Roads = roads,
            Raster = raster
        };
    }

    /// <summary>
    /// Builds the context for a <b>raster</b> world: the zoned world plus the
    /// rasteriser plan (river geometry after the first smoothing stage). The
    /// rasteriser pass (P9) reads this plan and stamps the smoothed banks into
    /// the tile grid.
    /// </summary>
    public static PassContext ForRasterWorld(
        MapOptions options,
        MapGenerationOptions? generationOptions = null,
        TerrainOptions? terrainOptions = null,
        SettlementOptions? settlementOptions = null,
        ZoneOptions? zoneOptions = null,
        RasteriserOptions? rasteriserOptions = null)
    {
        var zoned = ForZonedWorld(options, generationOptions, terrainOptions, settlementOptions, zoneOptions);
        var plan = RasteriserPlan.Build(zoned.Terrain!, rasteriserOptions);

        return new PassContext
        {
            Options = zoned.Options,
            Generation = zoned.Generation,
            Bounds = zoned.Bounds,
            Seed = zoned.Seed,
            Water = zoned.Water,
            Network = zoned.Network,
            Terrain = zoned.Terrain,
            Settlements = zoned.Settlements,
            LandUse = zoned.LandUse,
            Raster = plan
        };
    }
}

/// <summary>
/// An ordered, validated list of passes — the pipeline itself.
///
/// <para>
/// Construction rejects duplicate ids, out-of-order ids and two passes writing
/// the same layer: each of those makes "the world is a function of the pass
/// list" false, and they are cheap to rule out once instead of debugging later.
/// Execution visits passes in order and hands each pass the same chunk's layer
/// set, so the only cross-pass channel is a declared layer.
/// </para>
/// </summary>
public sealed class PassPipeline
{
    private readonly IChunkPass[] passes;

    public PassPipeline(IEnumerable<IChunkPass> passes)
    {
        ArgumentNullException.ThrowIfNull(passes);
        this.passes = passes.ToArray();

        if (this.passes.Length == 0)
            throw new ArgumentException("A pipeline needs at least one pass.", nameof(passes));

        var seenIds = new HashSet<PassId>();
        var seenLayers = new HashSet<LayerId>();
        var previous = -1;

        foreach (var pass in this.passes)
        {
            if (pass.ReadRadius < 0)
                throw new ArgumentException($"{pass.Id} declares a negative read radius.", nameof(passes));

            if (pass.Id.Value <= previous)
                throw new ArgumentException(
                    $"Passes must have strictly ascending ids; {pass.Id} follows P{previous}.", nameof(passes));

            if (!seenIds.Add(pass.Id))
                throw new ArgumentException($"Pass id {pass.Id} is duplicated.", nameof(passes));

            if (!seenLayers.Add(pass.Output))
                throw new ArgumentException($"Layer {pass.Output} has more than one writer.", nameof(passes));

            previous = pass.Id.Value;
        }
    }

    public IReadOnlyList<IChunkPass> Passes => passes;

    /// <summary>The layer the last pass produces — the composite the contract serves.</summary>
    public LayerId TerminalLayer => passes[^1].Output;

    /// <summary>Runs every pass over one chunk, in order, and returns that chunk's layers.</summary>
    public ChunkLayers Execute(PassContext context, MapBounds chunkBounds)
    {
        var layers = new ChunkLayers(chunkBounds);
        foreach (var pass in passes)
            pass.Apply(context, layers);

        return layers;
    }
}