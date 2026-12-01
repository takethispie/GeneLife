using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Lots;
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
    /// the same change. The lot lattice is still the historical <see cref="BuildLots"/>.
    /// <br/>
    /// <b>8</b> — P6 "lots and zoning" (<c>LotZoningPass</c>): a lot's
    /// <see cref="MapZone"/> is now the projection of the pipeline's argmax land use
    /// plus a per-class floor, replacing the concentric centre-distance ring rule. The
    /// terrain does not move (the tile digests are unchanged), but the lots' zones and
    /// the signature do — the same relationship version 5 had to version 4.
    /// </summary>
    public const int GeneratorVersion = 8;

    public GeneratedMap Generate(MapOptions options, MapGenerationOptions? generationOptions = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        generationOptions ??= MapGenerationOptions.Default;

        var bounds = options.Bounds;

        // The production cut-over: the world's immutable inputs are built once
        // (terrain, settlements, argmax land use, roads, raster plan) and the five
        // world-generation passes run over them. Tiles are rendered a chunk at a
        // time, so a chunk-on-demand read executes the pipeline once per chunk.
        var terrainOptions = ResolveTerrainOptions(options);
        var context = PassContext.ForProductWorld(options, generationOptions, terrainOptions);
        var pipeline = CreatePipeline();
        var tiles = TileGrid.FromChunkRenderer(bounds, 64, chunk => RenderChunk(pipeline, context, chunk));

        // P6 (lots and zoning): the lot lattice is still the historical BuildLots, but a lot's
        // zone is now the projection of the pipeline's argmax land use (LotZoningPass) rather
        // than a concentric ring.
        var lots = BuildLots(bounds, generationOptions);
        new LotZoningPass().Apply(context.LandUse!, generationOptions, lots);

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
