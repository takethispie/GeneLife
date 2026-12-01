using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Raster;
using Genelife.Map.Generation.Roads;
using Genelife.Map.Generation.Settlement;
using Genelife.Map.Generation.Terrain;
using Genelife.Map.Generation.Zoning;

namespace Genelife.Map;

/// <summary>
/// Deterministic map structure generator. Produces terrain, roads, lots and
/// spawn points; never creates buildings.
///
/// Generation is a pure function of the coordinate (Rule 1 of
/// <c>docs/research/world-scale-migration-32000.md</c> §4.1): the generator no
/// longer materialises a dense <c>TileFlags[width * height]</c> grid, so a world
/// can be classified for a coordinate without the world existing as an array.
/// Water is no longer the exception that rule left behind — it is a per-coordinate
/// predicate (<see cref="WaterField"/>), not a sequential rejection sample, so
/// there is now <b>no</b> per-world structure in the generator at all and a chunk
/// costs <c>O(chunkSize^2)</c> at any coordinate.
/// </summary>
public sealed class MapGenerator
{
    /// <summary>
    /// Generator algorithm version.<br/>
    /// This is part of the world's canonical signature, so it MUST be bumped
    /// whenever <see cref="Generate"/> (via <see cref="TerrainClassifyPass.Classify"/>, the water
    /// field, or the zone rule) starts producing a different result for a
    /// coordinate. A signature is only sound while a deterministic function's
    /// identity is exactly its inputs, so leaving this constant behind would let
    /// two different worlds share a signature that lies. Bump it — never recompute
    /// the tiles into the signature to "prove" a change.<br/>
    /// <b>5</b> — zoning moved from a lot-index quota to a spatial rule
    /// (centre-distance bands + coarse hash); see
    /// <c>docs/research/road-network-zoning.md</c> §6.1. The terrain is unchanged
    /// (the tile digests do not move), but the lots' zones and the signature do.<br/>
    /// <b>6</b> — the road network became tiered over a density/region field
    /// (§6.2-6.4): arterials + ring collectors + the dense core grid, the
    /// residential lattice unchanged, a coarser industrial lattice with routed
    /// links, and routed lanes only in nature. The terrain DOES move this time
    /// (roads are no longer a single uniform lattice), so the golden tile digests
    /// are re-pinned in the same change and the spec string carries the new
    /// region/arterial/lane options.<br/>
    /// <b>6</b> — the tiered road network (§6.2-6.4), still byte-identical to the
    /// pre-pipeline map.<br/>
    /// <b>7</b> — production runs the world-generation pass pipeline
    /// (<see cref="TerrainSamplePass"/> → <see cref="SettlementSitingPass"/> →
    /// <see cref="LandUsePass"/> → <see cref="RoadPass"/> → <see cref="RasteriserPass"/>)
    /// instead of the single pinned classifier. This is the first deliberate,
    /// non-byte-identical world change in the chain: the terrain, the argmax land
    /// use and the road network all move, so the golden digests are re-pinned in
    /// the same change. The lot layer is still produced by the historical
    /// <see cref="BuildLots"/> because the pipeline's P6 lot layer is unimplemented.
    /// </summary>
    public const int GeneratorVersion = 7;

    public GeneratedMap Generate(MapOptions options, MapGenerationOptions? generationOptions = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        generationOptions ??= MapGenerationOptions.Default;

        var bounds = options.Bounds;

        // The legacy lot layer (P6 — lots and zoning — is unimplemented) is a buildable-parcel
        // grid: a building may sit on a lot only when one of the lot's edges is a road
        // (WorldMap.HasRoadAccess) and the lot interior is dry. The world-generation pipeline
        // is a 16 km-calibrated, settlement-confined model — measured, 128² seed 31 has zero
        // road tiles at all and 256² seed 1 gives only 40 of 100 lots a road — so below the
        // product extent it cannot serve that contract. This is the canvas-relative rule:
        // below the product extent the historical classifier is the world, so the legacy lot
        // layer and every legacy consumer keep working; at the product extent the pipeline is
        // the world and the shipped map is unchanged.
        if (UsesLotContract(options))
            return GenerateLegacy(options, generationOptions, bounds);

        // The production cut-over: the world's immutable inputs are built once
        // (terrain, settlements, argmax land use, roads, raster plan) and the five
        // world-generation passes run over them. Tiles are rendered a chunk at a
        // time, so a chunk-on-demand read executes the pipeline once per chunk.
        var terrainOptions = ResolveTerrainOptions(options);
        var context = PassContext.ForProductWorld(options, generationOptions, terrainOptions);
        var pipeline = CreatePipeline();
        var tiles = TileGrid.FromChunkRenderer(bounds, 64, chunk => RenderChunk(pipeline, context, chunk));

        // The lot layer has no pipeline equivalent: P6 (lots and zoning) is not
        // implemented. Keep the historical lots and zones, and name them rather than
        // synthesising a stand-in. The ring evidence for this cut-over comes from the
        // pipeline's land use and road pattern, not from MapLot.Zone.
        var lots = BuildLots(bounds, generationOptions);
        AssignZones(lots, bounds, options.Seed, generationOptions);

        var spawns = BuildSpawnPoints(tiles, bounds);
        var signature = ComputeSignature(options, generationOptions);

        return new GeneratedMap
        {
            Options = options,
            Tiles = tiles,
            Lots = lots,
            SpawnPoints = spawns,
            CanonicalSignature = signature,
            // The pipeline's road output is RoadNetworkModel; the legacy lattice is
            // not produced by this path. Consumers that need the old lattice must keep
            // using a legacy context.
            RoadNetwork = null,
            PipelineRoads = context.Roads,
            RoadSpacing = Math.Max(4, generationOptions.RoadSpacing)
        };
    }

    /// <summary>
    /// The historical world below the product extent: the pinned
    /// <see cref="TerrainClassifyPass"/> over the legacy water predicate and the tiered road
    /// network. It is the tile contract the legacy lot layer (kept until P6) and every legacy
    /// consumer — the lot frontage, the dry-lot water, <see cref="ChunkTerrain"/>'s lattice
    /// overview — were written against, and below the product extent nothing here differs
    /// from the world before the cut-over.
    /// </summary>
    private static GeneratedMap GenerateLegacy(
        MapOptions options,
        MapGenerationOptions generationOptions,
        MapBounds bounds)
    {
        var context = PassContext.ForMap(options, generationOptions);
        var classifier = new TerrainClassifyPass();
        var tiles = TileGrid.Lazy(bounds, tile => classifier.Classify(context, tile));

        var lots = BuildLots(bounds, generationOptions);
        AssignZones(lots, bounds, options.Seed, generationOptions);

        return new GeneratedMap
        {
            Options = options,
            Tiles = tiles,
            Lots = lots,
            SpawnPoints = BuildSpawnPoints(tiles, bounds),
            CanonicalSignature = ComputeSignature(options, generationOptions),
            RoadNetwork = context.Network,
            PipelineRoads = null,
            RoadSpacing = Math.Max(4, generationOptions.RoadSpacing)
        };
    }

    /// <summary>
    /// Whether the world is generated by the historical classifier instead of the
    /// world-generation pipeline — the canvas-relative rule of <see cref="Generate"/>.
    ///
    /// <para>
    /// The legacy lot layer (<see cref="BuildLots"/> + <see cref="AssignZones"/>) is retained
    /// until P6 (lots and zoning) is implemented, and a lot is buildable only when one of its
    /// edges is a road (<c>WorldMap.HasRoadAccess</c>) and its interior is dry. The pipeline's
    /// road network is settlement-confined and 16 km-calibrated, so below the product extent
    /// its frontage density is far too low for the lot pitch — measured: 128² seed 31 has zero
    /// road tiles at all, and 256² seed 1 gives only 40 of 100 lots a road, so the 256²
    /// Scaffold cannot hold <c>WorldPopulation.Default</c> and every map create throws
    /// <c>NoAvailableLot</c>. At the product extent the pipeline world is retained unchanged.
    /// </para>
    /// </summary>
    public static bool UsesLotContract(MapOptions options) =>
        Math.Min(options.Width, options.Height) < MapOptions.Default.Width;

    /// <summary>
    /// The production pass pipeline: terrain sample, settlement siting, argmax land use,
    /// roads and the rasteriser. This is the only production construction site; the
    /// identical lists in the tests are test fixtures.
    /// </summary>
    public static PassPipeline CreatePipeline() => new(new IChunkPass[]
    {
        new TerrainSamplePass(),
        new SettlementSitingPass(),
        new LandUsePass(),
        new RoadPass(),
        new RasteriserPass()
    });

    /// <summary>
    /// The canvas-relative relief rule. The terrain amplitudes are a property of the 16 km
    /// product canvas (study §10); a smaller canvas gets proportionally smaller relief so the
    /// slope stays in the same physical range. At the product extent the scale is exactly 1 and
    /// this returns <see cref="TerrainOptions.Default"/> unchanged, so the shipped world does not
    /// move. Below the product extent the scale is <c>min(1, extent / 16 km)</c>.
    /// </summary>
    public static TerrainOptions ResolveTerrainOptions(MapOptions options)
    {
        var extent = Math.Min(options.Width, options.Height);
        var scale = Math.Min(1.0, extent / (double)MapOptions.Default.Width);
        if (scale >= 1.0)
            return TerrainOptions.Default;

        var min = (int)Math.Round(TerrainOptions.Default.ReliefMinMetres * scale);
        var max = (int)Math.Round(TerrainOptions.Default.ReliefMaxMetres * scale);
        return TerrainOptions.Default with
        {
            ReliefMinMetres = Math.Max(1, min),
            ReliefMaxMetres = Math.Max(2, max)
        };
    }

    private static TileFlags[] RenderChunk(PassPipeline pipeline, PassContext context, MapBounds chunk)
    {
        var layers = pipeline.Execute(context, chunk);
        var raster = layers.Read(LayerIds.RasterTiles);
        var roads = layers.Read(LayerIds.Road);
        var flags = new TileFlags[chunk.Area];

        var index = 0;
        for (var y = chunk.MinY; y <= chunk.MaxY; y++)
        {
            for (var x = chunk.MinX; x <= chunk.MaxX; x++)
            {
                var value = (TileFlags)raster[x, y];
                if (roads[x, y] != 0)
                    value |= TileFlags.Road;
                flags[index++] = value;
            }
        }

        return flags;
    }

    private static List<MapLot> BuildLots(MapBounds bounds, MapGenerationOptions options)
    {
        var lots = new List<MapLot>();
        var spacing = Math.Max(4, options.RoadSpacing);
        var nextId = 1;

        var firstX = FirstMultipleAtOrAfter(bounds.MinX, spacing);
        var firstY = FirstMultipleAtOrAfter(bounds.MinY, spacing);

        for (var roadX = firstX; roadX + spacing <= bounds.MaxX; roadX += spacing)
        {
            for (var roadY = firstY; roadY + spacing <= bounds.MaxY; roadY += spacing)
            {
                var lotBounds = new MapBounds(
                    roadX + 1,
                    roadY + 1,
                    roadX + spacing - 1,
                    roadY + spacing - 1);

                if (lotBounds.Area < options.MinLotTiles)
                    continue;
                if (lotBounds.MaxX > bounds.MaxX || lotBounds.MaxY > bounds.MaxY)
                    continue;

                lots.Add(new MapLot
                {
                    Id = new LotId(nextId++),
                    Bounds = lotBounds,
                    Zone = MapZone.Mixed
                });
            }
        }

        return lots;
    }

    private static int FirstMultipleAtOrAfter(int value, int modulus)
    {
        var remainder = Mod(value, modulus);
        return remainder == 0 ? value : value + (modulus - remainder);
    }

    /// <summary>
    /// Assign each lot a <see cref="MapZone"/> <b>spatially</b>. Parks scatter by
    /// the hash; every other lot falls into a centre-distance ring — the normalised
    /// distance to the world centre, jittered by the coarse hash so the ring edges
    /// are irregular — with the classes ordered from the core outwards (Commercial,
    /// Civic, Education, Mixed, Residential, Industrial, Wilderness). A pure
    /// function of the coordinates and the seed; no lot-index quota, no state
    /// (Rule 1 of <c>docs/research/world-scale-migration-32000.md</c> §4.1;
    /// determinism §3 of <c>docs/research/road-network-zoning.md</c>).
    ///
    /// <para>
    /// The per-ring counts are exact shares of the settled lots. That is deliberate:
    /// the lot consumers place a building of kind K only on a K or
    /// <see cref="MapZone.Mixed"/> lot, so a purely random mix lets a small world
    /// (the 128² tests) occasionally run out of Civic or Commercial lots and fail a
    /// map create. Exact proportions keep every world buildable while the ring order
    /// keeps the assignment spatial.
    /// </para>
    /// </summary>
    private static void AssignZones(
        List<MapLot> lots,
        MapBounds bounds,
        int seed,
        MapGenerationOptions options)
    {
        if (lots.Count == 0)
            return;

        var centreX = (bounds.MinX + bounds.MaxX) / 2.0;
        var centreY = (bounds.MinY + bounds.MaxY) / 2.0;
        var halfWidth = Math.Max(1.0, bounds.Width / 2.0);
        var halfHeight = Math.Max(1.0, bounds.Height / 2.0);
        var cell = Math.Max(1, options.ZoneCellSize);
        var parkCutoff = options.ParkPercent / 100.0;

        // Parks scatter independently of the rings — a park can appear anywhere.
        var settled = new List<(MapLot Lot, double Key)>(lots.Count);
        foreach (var lot in lots)
        {
            var cx = (lot.Bounds.MinX + lot.Bounds.MaxX) / 2;
            var cy = (lot.Bounds.MinY + lot.Bounds.MaxY) / 2;

            if (ZoneNoise01(cx, cy, seed ^ 0x5041524B) < parkCutoff)
            {
                lot.Zone = MapZone.Park;
                continue;
            }

            var nx = (cx - centreX) / halfWidth;
            var ny = (cy - centreY) / halfHeight;
            var d = Math.Sqrt(nx * nx + ny * ny);

            // The coarse hash pushes the ring boundary in and out, so the bands read
            // as organic districts rather than perfect concentric circles.
            var jitter = (ZoneNoise01(FloorDiv(cx, cell), FloorDiv(cy, cell), seed ^ 0x52494E47) - 0.5)
                         * 2.0 * options.RingJitter;

            settled.Add((lot, d + jitter));
        }

        // Order from the centre outwards; the id tie-break makes it a total order, so
        // the result is reproducible across processes and machines.
        settled.Sort((a, b) =>
        {
            var c = a.Key.CompareTo(b.Key);
            return c != 0 ? c : a.Lot.Id.Value.CompareTo(b.Lot.Id.Value);
        });

        // Rings from the centre out, carrying the map's proportions. The running
        // percentage keeps the integer counts from drifting with rounding.
        var rings = new (MapZone Zone, int Percent)[]
        {
            (MapZone.Commercial, options.CommercialPercent),
            (MapZone.Civic, options.CivicPercent),
            (MapZone.Education, options.EducationPercent),
            (MapZone.Mixed, options.MixedPercent),
            (MapZone.Residential, options.ResidentialPercent),
            (MapZone.Industrial, options.IndustrialPercent),
            (MapZone.Wilderness, options.WildernessPercent)
        };

        var total = settled.Count;
        var running = 0;
        var start = 0;
        foreach (var (zone, percent) in rings)
        {
            running += percent;
            var end = Math.Clamp(total * running / 100, start, total);
            for (var i = start; i < end; i++)
                settled[i].Lot.Zone = zone;
            start = end;
        }

        // Any rounding remainder (when the ring percentages sum to under 100) belongs
        // to the broad settled middle.
        for (var i = start; i < total; i++)
            settled[i].Lot.Zone = MapZone.Residential;
    }

    private static int FloorDiv(int value, int divisor)
    {
        var q = value / divisor;
        if (value % divisor != 0 && (value < 0) != (divisor < 0))
            q--;
        return q;
    }

    /// <summary>
    /// Uniform hash of the coordinate into <c>[0, 1)</c> — a splitmix64 finalizer
    /// over <c>(x, y, seed)</c>, the same construction as <see cref="WaterField"/>'s
    /// noise, so the zone rule is seed-reproducible (§3). Kept separate from the
    /// water hash on purpose: re-pinning water must never silently move the zones.
    /// </summary>
    private static double ZoneNoise01(int x, int y, int seed)
    {
        var h = unchecked(
            (ulong)(uint)x * 0x9E3779B97F4A7C15UL ^
            (ulong)(uint)y * 0xC2B2AE3D27D4EB4FUL ^
            (ulong)(uint)seed * 0x165667B19E3779F9UL);

        h = Mix64(h);
        return (h >> 11) * (1.0 / 9007199254740992.0);
    }

    private static ulong Mix64(ulong z)
    {
        unchecked
        {
            z += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }

    private static List<TileCoord> BuildSpawnPoints(TileGrid tiles, MapBounds bounds)
    {
        var spawns = new List<TileCoord>();
        var center = new TileCoord(0, 0);
        if (IsWalkable(tiles[center]))
            spawns.Add(center);

        for (var radius = 1; radius <= Math.Max(bounds.Width, bounds.Height) && spawns.Count < 8; radius++)
        {
            for (var y = -radius; y <= radius; y++)
            {
                for (var x = -radius; x <= radius; x++)
                {
                    if (Math.Max(Math.Abs(x), Math.Abs(y)) != radius)
                        continue;
                    var tile = new TileCoord(x, y);
                    if (!bounds.Contains(tile))
                        continue;
                    if (IsWalkable(tiles[tile]) && !spawns.Contains(tile))
                        spawns.Add(tile);
                }
            }
        }

        return spawns;
    }

    /// <summary>
    /// Hashes the generator SPEC, not its output. A deterministic function's
    /// identity is its inputs, so <c>SHA256(MapId | GeneratorVersion | seed |
    /// size | generation params)</c> identifies the world in a few dozen bytes —
    /// where hashing the tiles would need gigabytes of text at 32000×32000.
    /// The same spec string is hashed for the same inputs, so the value is
    /// stable across processes and machines.
    /// </summary>
    private static string ComputeSignature(MapOptions options, MapGenerationOptions generation)
    {
        var spec = new StringBuilder()
            .Append("MapGenerator|").Append(GeneratorVersion).Append('|')
            .Append(options.MapId).Append('|')
            .Append(options.Version).Append('|')
            .Append(options.Seed).Append('|')
            .Append(options.Width).Append('|')
            .Append(options.Height).Append('|')
            .Append(options.TileSize.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(generation.RoadSpacing).Append('|')
            .Append(generation.BlockPadding).Append('|')
            .Append(generation.WaterFraction.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(generation.MinLotTiles).Append('|')
            .Append(generation.ZoneCellSize).Append('|')
            .Append(generation.ParkPercent).Append('|')
            .Append(generation.CommercialPercent).Append('|')
            .Append(generation.CivicPercent).Append('|')
            .Append(generation.EducationPercent).Append('|')
            .Append(generation.MixedPercent).Append('|')
            .Append(generation.ResidentialPercent).Append('|')
            .Append(generation.IndustrialPercent).Append('|')
            .Append(generation.WildernessPercent).Append('|')
            .Append(generation.RingJitter.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(generation.CoreRadius.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(generation.ResidentialRadius.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(generation.IndustrialRadius.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(generation.IndustrialSpacingMultiplier).Append('|')
            .Append(generation.ArterialCount).Append('|')
            .Append(generation.CollectorRings).Append('|')
            .Append(generation.OuterAnchorCount).Append('|')
            .Append(generation.LaneWaterPenalty.ToString("R", CultureInfo.InvariantCulture));

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(spec.ToString())));
    }

    private static bool IsWalkable(TileFlags flags) =>
        (flags & (TileFlags.Water | TileFlags.Occupied | TileFlags.Reserved)) == 0 &&
        (flags & (TileFlags.Land | TileFlags.Road)) != 0;

    private static int Mod(int value, int modulus)
    {
        var result = value % modulus;
        return result < 0 ? result + modulus : result;
    }
}
