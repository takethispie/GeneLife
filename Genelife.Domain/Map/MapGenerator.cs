using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Lots;
using Genelife.Map.Generation.Palette;
using Genelife.Map.Generation.Raster;
using Genelife.Map.Generation.Roads;
using Genelife.Map.Generation.Settlement;
using Genelife.Map.Generation.Terrain;
using Genelife.Map.Generation.Zoning;
using Genelife.Map.Store;

namespace Genelife.Map;

/// <summary>
/// Deterministic map structure generator. Produces terrain, roads, lots and
/// spawn points; never creates buildings.
///
/// Generation is a pure function of the coordinate (Rule 1 of
/// <c>docs/archive/world-scale-migration-32000.md</c> §4.1): the generator no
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
    /// <c>docs/archive/road-network-zoning.md</c> §6.1. The terrain is unchanged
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
    /// <br/>
    /// <b>9</b> — the road network reads as a hierarchy, not a lattice. The three
    /// interleaved full-span lattices (§6.1's "hierarchical jittered grid") are replaced
    /// by a trunk network — highways, boulevards and arterials as a tree over the largest
    /// settlements — over district streets: collectors everywhere settled, and locals only
    /// inside the residential fabric. At the product extent the tiles therefore move (the
    /// roads are the world), so the pipeline signature moves with the version; the legacy
    /// tile digests below are untouched because the legacy classifier is the world below
    /// the product extent.
    /// <br/>
    /// <b>10</b> — the road hierarchy is rebuilt as a tree (<c>t_b6593e57</c>,
    /// <c>docs/archive/road-network-zoning.md</c> §12): highways are a minimum-spanning
    /// tree over the top settlements plus extra long non-crossing branches, boulevards a
    /// landmark tree, arterials short connectors to the nearest trunk node, and
    /// collectors/locals confined to the settled fabric. Version 9 had already consumed a
    /// first road rewrite (<c>#215</c>), so this second, distinct world rule takes the
    /// next value — two different road rules must never share a signature. The legacy
    /// tile digests below are untouched (the legacy classifier is the world below the
    /// product extent); the pipeline spec signature moves with the version.
    /// <br/>
    /// <b>11</b> — the district grid stops being one world-spanning lattice (<c>t_6991390f</c>):
    /// the collector frame's spacing now varies corridor to corridor instead of holding one
    /// pitch across the map, and the residential fabric is planned per cell — its own block
    /// size, its own offsets, its own street extents, some streets dead-ending — instead of
    /// one 96-tile lattice in phase across the world. This is the "ugly road grid" the PO
    /// reported, so the pipeline world moves on purpose and the spec signature moves with
    /// the version. The legacy tile digests below are untouched (the legacy classifier is
    /// the world below the product extent).
    /// <br/>
    /// <b>12</b> — the artery tier (<c>t_d8192baa</c>): the corridor frame gains a second, wider pass at
    /// the target's own arterial interval, so the width ladder is visible at city zoom instead of a
    /// highway followed by kilometres of nothing. A distinct world rule, so the version moves with it.
    /// <br/>
    /// <b>13</b> — the land-use map varies below the 64-tile chunk (<c>t_1b1372b8</c>), so the
    /// world stops reading as four axis-aligned rectangles. Two changes, one cause: the shipped
    /// zoning lattice was <b>96 tiles</b> — coarser than the chunk it is sampled in — so a fill was
    /// uniform across a whole block, and the natural cover that colours the 69 % of the ground the
    /// argmax leaves as <see cref="Zone.Nature"/> was the <i>region</i> biome, whose Whittaker band
    /// edges are straight lines across the map because pass 4's temperature is a linear ramp with no
    /// noise term. The lattice is now 32 tiles (two blocks per chunk) and the cover is resolved per
    /// tile through a domain warp (<c>TerrainModel.NaturalCoverAt</c>). The land-use field, the lots'
    /// zones, the road density field and the signature all move with it.
    /// <br/>
    /// <b>14</b> — the land-use boundary is organic at tile scale. The block lattice is still the
    /// authority (the argmax and the §8.4 relaxation are unchanged, so <c>Blocks</c>, the manifest and
    /// this signature's block inputs do not move), but <see cref="Zoning.LandUseModel.ClassifyAt"/>
    /// now samples it at a deterministic, seed-derived <b>domain-warped</b> coordinate: a coarse
    /// (7 tiles / 128) plus a fine (3 tiles / 28) displacement bends a district edge by several tiles
    /// instead of stepping along the 32-tile block grid. The shipped tile class therefore changes for
    /// the same seed — the deliberate world change this version records — while the raster dimensions,
    /// the wire format and the block map are untouched.
    /// </summary>
    public const int GeneratorVersion = 14;

    public GeneratedMap Generate(MapOptions options, MapGenerationOptions? generationOptions = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        generationOptions ??= MapGenerationOptions.Default;

        var bounds = options.Bounds;

        // The lot lattice is a buildable-parcel grid: a building may sit on a lot only when one of
        // the lot's edges is a road (WorldMap.HasRoadAccess) and the lot interior is dry. The
        // world-generation pipeline is a 16 km-calibrated, settlement-confined model — measured,
        // 128² seed 31 has zero road tiles at all and 256² seed 1 gives only 40 of 100 lots a road
        // — so below the product extent it cannot serve that contract for the TILES. This is the
        // canvas-relative rule: below the product extent the historical classifier is the world, so
        // the legacy lot lattice and every legacy consumer keep working; at the product extent the
        // pipeline is the world and the shipped map is unchanged. The lot ZONES are the pipeline's
        // argmax projection at every extent (P6) — see GenerateLegacy.
        if (UsesLotContract(options))
            return GenerateLegacy(options, generationOptions, bounds);

        // The production cut-over: the world's immutable inputs are built once
        // (terrain, settlements, argmax land use, roads, raster plan) and the five
        // world-generation passes run over them. Tiles are rendered a chunk at a
        // time, so a chunk-on-demand read executes the pipeline once per chunk.
        var terrainOptions = ResolveTerrainOptions(options);
        var context = PassContext.ForProductWorld(options, generationOptions, terrainOptions);
        var pipeline = CreatePipeline();

        // P1 (docs/plans/worldgen-rewrite/README.md §4): the chunk store sits between the pass pipeline
        // and every reader, so the world's tiles have exactly ONE read path — base ⊕ journal deltas, or a
        // baked record. The base is RenderChunk, unchanged; with an empty journal and no baked record the
        // store hands back precisely what the pipeline produced, which is why this rewrite ships without
        // moving a single served byte.
        var store = new ChunkStore(bounds, chunk => RenderChunk(pipeline, context, chunk));
        var tiles = TileGrid.FromChunkRenderer(bounds, ChunkStore.ChunkSize, chunk => store.Materialise(chunk));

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
            RoadSpacing = Math.Max(4, generationOptions.RoadSpacing),
            // The per-tile land use (zone from pass 7, biome/material from the terrain model),
            // combined through the generator's own palette. Published per coarse cell by
            // GET /api/map/landuse so the whole-world look is the generator's ~50-fill ground.
            LandUse = new LandUseField(context.LandUse!, context.Terrain!, context.Seed),
            ChunkStore = store
        };
    }

    /// <summary>
    /// The historical world below the product extent: the pinned
    /// <see cref="TerrainClassifyPass"/> over the legacy water predicate and the tiered road
    /// network. It is the tile contract every legacy consumer — the lot frontage, the dry-lot
    /// water, <see cref="ChunkTerrain"/>'s lattice overview — was written against, and below the
    /// product extent the TILES here differ in nothing from the world before the cut-over. The lot
    /// ZONES do not use the ring rule any more: they are the P6 projection
    /// (<see cref="LotZoningPass"/>) of the pipeline's argmax land use for this canvas, exactly as
    /// at the product extent.
    /// </summary>
    private static GeneratedMap GenerateLegacy(
        MapOptions options,
        MapGenerationOptions generationOptions,
        MapBounds bounds)
    {
        var context = PassContext.ForMap(options, generationOptions);
        var classifier = new TerrainClassifyPass();

        // The same store seam as the product world: the legacy classifier becomes a per-chunk base
        // render, and readers keep one read path. Values are identical to the per-tile lazy grid this
        // replaced (the classifier is a pure function of the coordinate) — only the caching granularity
        // changed, from one tile at a time to one chunk at a time.
        var store = new ChunkStore(bounds, chunk => RenderLegacyChunk(classifier, context, chunk));
        var tiles = TileGrid.FromChunkRenderer(bounds, ChunkStore.ChunkSize, chunk => store.Materialise(chunk));

        // P6 (lots and zoning) is the same rule at every extent: a lot's zone is the projection of
        // the world-generation pipeline's argmax land use plus a class floor (LotZoningPass). The
        // canvas-relative rule above governs the TILES, water and roads only — the lot lattice, and
        // so the zone rule, does not depend on which classifier made the tiles. The land use here is
        // the pipeline model for this canvas (relief scaled by ResolveTerrainOptions), so a small
        // world gets the same district shape a product world does, not concentric rings.
        var zoning = PassContext.ForZonedWorld(options, generationOptions, ResolveTerrainOptions(options));
        var lots = BuildLots(bounds, generationOptions);
        new LotZoningPass().Apply(zoning.LandUse!, generationOptions, lots);

        return new GeneratedMap
        {
            Options = options,
            Tiles = tiles,
            Lots = lots,
            SpawnPoints = BuildSpawnPoints(tiles, bounds),
            CanonicalSignature = ComputeSignature(options, generationOptions),
            RoadNetwork = context.Network,
            PipelineRoads = null,
            RoadSpacing = Math.Max(4, generationOptions.RoadSpacing),
            // Same land-use rule at every extent: the tiles are the legacy classifier's but the
            // ground colouring is the pipeline's zoning model for this canvas (see GenerateLegacy).
            LandUse = new LandUseField(zoning.LandUse!, zoning.Terrain!, zoning.Seed),
            ChunkStore = store
        };
    }

    /// <summary>
    /// Whether the world is generated by the historical classifier instead of the
    /// world-generation pipeline — the canvas-relative rule of <see cref="Generate"/>.
    ///
    /// <para>
    /// The legacy lot lattice (<see cref="BuildLots"/>) is a buildable-parcel grid, and a lot is
    /// buildable only when one of its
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

    /// <summary>
    /// Renders one chunk's tiles: the rasteriser's ground with the pass-8 road layer ORed in.
    ///
    /// <para>
    /// <b>This is the ONE place the pipeline's roads enter the tile contract.</b> The rasteriser
    /// pass deliberately stamps no roads (it writes ground only), so without this composition
    /// <see cref="GeneratedMap.FlagsAt"/> — and therefore <c>GET /api/map/chunks</c>, the whole-map
    /// snapshot and the golden digests — would report open country everywhere while
    /// <see cref="GeneratedMap.PipelineRoads"/> still holds the network. Nothing throws: the
    /// overview keeps showing a town and the chunk API answers <c>Road 0</c>. Measured on world
    /// <c>4F7ED00A…</c> (8x8-chunk town window, 262,144 tiles): 23,693 road tiles = 9.04%, exactly
    /// the generator's road count; break this line and both numbers become 0.
    /// <c>MapChunkTileContractTests</c> fails if it is ever removed.
    /// </para>
    /// </summary>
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
                // The tile contract's roads (see this method's summary): a road tile must stay a
                // road ON its ground — Land|Road, or Water|Road on a bridge.
                if (roads[x, y] != 0)
                    value |= TileFlags.Road;
                flags[index++] = value;
            }
        }

        return flags;
    }

    /// <summary>
    /// Renders one chunk of a LEGACY world: the pinned <see cref="TerrainClassifyPass"/> applied to each
    /// tile of the chunk, in chunk-local row-major order. This is the per-chunk form of the per-tile lazy
    /// classifier it replaces, so the tile values are identical; it exists so a legacy world has the same
    /// <c>ChunkStore</c> read path a product world has (P1 of the world-gen rewrite), not a second one.
    /// </summary>
    private static TileFlags[] RenderLegacyChunk(TerrainClassifyPass classifier, PassContext context, MapBounds chunk)
    {
        var tiles = new TileFlags[chunk.Area];
        var index = 0;
        for (var y = chunk.MinY; y <= chunk.MaxY; y++)
        {
            for (var x = chunk.MinX; x <= chunk.MaxX; x++)
                tiles[index++] = classifier.Classify(context, new TileCoord(x, y));
        }

        return tiles;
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
    /// The canonical spec fields, in signature order, as <c>(name, value)</c>. This is the <b>one</b>
    /// definition of what a world's identity is: <see cref="ComputeSignature"/> hashes the values joined
    /// with <c>|</c>, and P4's save writes the same fields explicitly (never as one nullable options
    /// object), so a restore can recompute the hash <i>and</i> name the field that moved when it cannot
    /// reproduce it.
    /// </summary>
    public static IReadOnlyList<(string Field, string Value)> DescribeSpec(
        MapOptions options,
        MapGenerationOptions generation)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(generation);

        return
        [
            ("generator", "MapGenerator"),
            ("generatorVersion", GeneratorVersion.ToString(CultureInfo.InvariantCulture)),
            ("mapId", options.MapId),
            ("version", options.Version.ToString(CultureInfo.InvariantCulture)),
            ("seed", options.Seed.ToString(CultureInfo.InvariantCulture)),
            ("width", options.Width.ToString(CultureInfo.InvariantCulture)),
            ("height", options.Height.ToString(CultureInfo.InvariantCulture)),
            ("tileSize", options.TileSize.ToString("R", CultureInfo.InvariantCulture)),
            ("roadSpacing", generation.RoadSpacing.ToString(CultureInfo.InvariantCulture)),
            ("blockPadding", generation.BlockPadding.ToString(CultureInfo.InvariantCulture)),
            ("waterFraction", generation.WaterFraction.ToString("R", CultureInfo.InvariantCulture)),
            ("minLotTiles", generation.MinLotTiles.ToString(CultureInfo.InvariantCulture)),
            ("zoneCellSize", generation.ZoneCellSize.ToString(CultureInfo.InvariantCulture)),
            ("parkPercent", generation.ParkPercent.ToString(CultureInfo.InvariantCulture)),
            ("commercialPercent", generation.CommercialPercent.ToString(CultureInfo.InvariantCulture)),
            ("civicPercent", generation.CivicPercent.ToString(CultureInfo.InvariantCulture)),
            ("educationPercent", generation.EducationPercent.ToString(CultureInfo.InvariantCulture)),
            ("mixedPercent", generation.MixedPercent.ToString(CultureInfo.InvariantCulture)),
            ("residentialPercent", generation.ResidentialPercent.ToString(CultureInfo.InvariantCulture)),
            ("industrialPercent", generation.IndustrialPercent.ToString(CultureInfo.InvariantCulture)),
            ("wildernessPercent", generation.WildernessPercent.ToString(CultureInfo.InvariantCulture)),
            ("ringJitter", generation.RingJitter.ToString("R", CultureInfo.InvariantCulture)),
            ("coreRadius", generation.CoreRadius.ToString("R", CultureInfo.InvariantCulture)),
            ("residentialRadius", generation.ResidentialRadius.ToString("R", CultureInfo.InvariantCulture)),
            ("industrialRadius", generation.IndustrialRadius.ToString("R", CultureInfo.InvariantCulture)),
            ("industrialSpacingMultiplier", generation.IndustrialSpacingMultiplier.ToString(CultureInfo.InvariantCulture)),
            ("arterialCount", generation.ArterialCount.ToString(CultureInfo.InvariantCulture)),
            ("collectorRings", generation.CollectorRings.ToString(CultureInfo.InvariantCulture)),
            ("outerAnchorCount", generation.OuterAnchorCount.ToString(CultureInfo.InvariantCulture)),
            ("laneWaterPenalty", generation.LaneWaterPenalty.ToString("R", CultureInfo.InvariantCulture))
        ];
    }

    /// <summary>
    /// The world's identity: a SHA-256 over <see cref="DescribeSpec"/>'s values, in order, joined by
    /// <c>|</c>. Unchanged from the signature every save and client cache already carries — P4 only makes
    /// its inputs addressable by name.
    /// </summary>
    public static string ComputeSignature(MapOptions options, MapGenerationOptions generation)
    {
        var spec = string.Join('|', DescribeSpec(options, generation).Select(field => field.Value));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(spec)));
    }

    /// <summary>
    /// A per-field digest of the canonical spec: field name → the first 16 hex characters of
    /// SHA-256(<c>name=value</c>). A save stores this beside the explicit spec so that when the recomputed
    /// <see cref="ComputeSignature"/> no longer matches the persisted one, the restore can say <b>which
    /// field</b> changed instead of only that the hash moved.
    /// </summary>
    public static IReadOnlyDictionary<string, string> SpecFieldDigests(
        MapOptions options,
        MapGenerationOptions generation)
    {
        var digests = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (field, value) in DescribeSpec(options, generation))
            digests[field] = FieldDigest(field, value);
        return digests;
    }

    /// <summary>The digest of one canonical spec field. See <see cref="SpecFieldDigests"/>.</summary>
    public static string FieldDigest(string field, string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{field}={value}")))[..16];

    /// <summary>
    /// The generator half of the world's identity (<c>docs/plans/worldgen-rewrite/README.md</c> §4 P4):
    /// the ordered pass pipeline as <c>id:passType:version:readRadius:outputLayer</c>, joined by
    /// <c>;</c>. One world carries exactly one manifest (PO ruling: no dual generator versions), so a
    /// change here is a migration or a regenerated world — never a per-chunk seam.
    /// </summary>
    public static string ComputePassManifest()
    {
        var passes = CreatePipeline().Passes;
        return string.Join(';', passes.Select(pass =>
            string.Create(
                CultureInfo.InvariantCulture,
                $"{pass.Id.Value}:{pass.GetType().Name}:{pass.Version}:{pass.ReadRadius}:{pass.Output.Value}")));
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
