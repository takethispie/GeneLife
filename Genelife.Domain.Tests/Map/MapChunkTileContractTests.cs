using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Genelife.Housing;
using Genelife.Map;

namespace Genelife.UnitTests.Map;

/// <summary>
/// Guards the tile/building half of the chunk wire contract on a PIPELINE world (card t_4faf069c).
///
/// <para>
/// A pipeline world keeps its roads in <see cref="GeneratedMap.PipelineRoads"/>, not in the
/// rasteriser's grid, so the tile flags the endpoint ships are only correct while
/// <c>MapGenerator</c>'s bulk creation run composes the two (it ORs <see cref="TileFlags.Road"/> into
/// the raster flags — <see cref="Genelife.Map.Generation.BulkTileGenerator"/>). That composition is the
/// single cut every reader depends on: if it is dropped,
/// <c>GeneratedMap.FlagsAt</c> goes road-less and <c>GET /api/map/chunks</c> silently ships a
/// road-free world while the generator's own model still has one. The measured drift this guards
/// against is exactly the shape the card described — so the assertion compares the WIRE against the
/// MODEL, never against a hardcoded tile list.
/// </para>
/// <para><b>Scenario, not fast loop.</b> The pipeline world only exists AT the product extent
/// (<see cref="MapGenerator.UsesLotContract"/> hands anything smaller to the legacy classifier), so these
/// tests cannot be shrunk without changing what they assert. They therefore build the product extent,
/// opt in explicitly, and carry the <c>Scenario</c> tag the fast loop filters on.</para>
/// </summary>
[Trait("Category", "Scenario")]
public class MapChunkTileContractTests
{
    private static SimulationEngine NewPipelineEngine()
    {
        // The pipeline is the world only AT the product extent (below it MapGenerator returns the
        // legacy classifier). RoadSpacing = the world width keeps the legacy lot lattice tiny and
        // WaterFraction = 0 keeps the window dry, so the read under test is the road composition.
        var engine = new SimulationEngine
        {
            AllowProductExtent = true,
            MapOptions = new MapOptions
            {
                Width = MapOptions.Default.Width,
                Height = MapOptions.Default.Height
            },
            MapGenerationOptions = new MapGenerationOptions
            {
                RoadSpacing = MapOptions.Default.Width,
                WaterFraction = 0f
            }
        };
        engine.Initialize();
        return engine;
    }

    /// <summary>
    /// The chunk's <see cref="MapTileRun"/>s carry exactly the road tiles the generator's
    /// <see cref="Genelife.Map.Generation.Roads.RoadNetworkModel"/> places in that chunk — not one
    /// more, not one fewer — and a road tile is a road ON ITS GROUND (Land | Road), so the client's
    /// ground and road layers can both be fed from the same run.
    /// </summary>
    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Pipeline_world_chunk_tiles_carry_every_road_the_generator_placed()
    {
        using var engine = NewPipelineEngine();
        var map = engine.MapContext!;
        var roads = map.Generated.PipelineRoads;
        Assert.NotNull(roads);

        var bounds = map.Options.Bounds;
        var (cx, cy) = FindFirstRoadChunk(roads!, bounds);

        var batch = engine.BuildMapChunks(cx, cy, cx, cy)!;
        var chunk = Assert.Single(batch.Chunks);
        var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(
            cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);

        var shipped = 0;
        foreach (var run in chunk.Tiles)
        {
            var flags = ParseFlags(run.Flags);
            if ((flags & TileFlags.Road) == 0)
                continue;

            shipped += run.Length;
            Assert.True(
                (flags & (TileFlags.Land | TileFlags.Water)) != 0,
                $"chunk({cx},{cy}) shipped a road run without its ground: \"{run.Flags}\" — a road " +
                "tile must stay a road ON Land|Water (a bridge carries Road|Water), never a bare Road flag");
        }

        var modelled = 0;
        for (var y = minY; y <= maxY; y++)
        {
            for (var x = minX; x <= maxX; x++)
            {
                if (roads!.IsRoadAt(x, y))
                    modelled++;
            }
        }

        Assert.True(modelled > 0, "the probe chunk was chosen for having roads but models none");
        Assert.Equal(modelled, shipped);
    }

    /// <summary>
    /// Flag composition changes across the map: the road-carrying chunk above is a minority of the
    /// chunk grid, so a world whose chunks ALL carried roads (the "everything is a road" failure) or
    /// NONE did (the road-less regression) is impossible. This pins the shape, not a count.
    /// </summary>
    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Pipeline_world_chunk_composition_varies_between_road_and_open_country()
    {
        using var engine = NewPipelineEngine();
        var map = engine.MapContext!;
        var roads = map.Generated.PipelineRoads!;
        var bounds = map.Options.Bounds;

        var (roadCx, roadCy) = FindFirstRoadChunk(roads, bounds);
        var (openCx, openCy) = FindFirstOpenChunk(roads, bounds, roadCx, roadCy);

        var roadBatch = engine.BuildMapChunks(roadCx, roadCy, roadCx, roadCy)!;
        var openBatch = engine.BuildMapChunks(openCx, openCy, openCx, openCy)!;

        Assert.Contains(
            roadBatch.Chunks[0].Tiles,
            run => (ParseFlags(run.Flags) & TileFlags.Road) != 0);
        Assert.DoesNotContain(
            openBatch.Chunks[0].Tiles,
            run => (ParseFlags(run.Flags) & TileFlags.Road) != 0);
    }

    /// <summary>
    /// The batch's <c>Buildings</c> list is the placements whose FOOTPRINT intersects the requested
    /// tile rect — nothing anchored outside it, nothing inside it omitted — and the plane and the
    /// list agree on the same buildings. Footprint intersection (not anchor containment) is the
    /// contract the card settled on: a building straddling the rect edge is still drawn in it.
    /// </summary>
    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Chunk_batch_buildings_are_exactly_the_footprints_intersecting_the_rect()
    {
        using var engine = new SimulationEngine();
        engine.Initialize();
        HousingBootstrap.CreateStock(engine.World!, engine.Economy!, 0, map: engine.MapContext!);

        var map = engine.MapContext!;
        Assert.NotEmpty(map.Map.Placements);

        // One chunk that holds a building's ANCHOR, addressed from the placement itself.
        var anchor = map.Map.Placements.First().Value.Anchor;
        var bounds = map.Options.Bounds;
        var (cx, cy) = MapChunkProtocol.TileToChunk(anchor.X, anchor.Y, bounds.MinX, bounds.MinY);

        var batch = engine.BuildMapChunks(cx, cy, cx, cy)!;
        var chunk = Assert.Single(batch.Chunks);

        var rect = new MapBounds(batch.MinX, batch.MinY, batch.MaxX, batch.MaxY);
        var expected = map.Map.Placements
            .Where(pair => pair.Value.Bounds.Intersects(rect))
            .Select(pair => pair.Key.Value)
            .OrderBy(id => id)
            .ToArray();
        var shipped = batch.Buildings.Select(building => building.NetworkId).OrderBy(id => id).ToArray();

        Assert.Equal(expected, shipped);
        Assert.All(batch.Buildings, building => Assert.True(building.Revision > 0,
            $"building {building.NetworkId} shipped revision 0 — a client cannot cache on it"));

        // The plane lists the ANCHORED buildings (a different, deliberately narrower set), and every
        // one of them must also be in the footprint list.
        Assert.NotNull(chunk.BuildingIds);
        Assert.All(chunk.BuildingIds!, reference => Assert.Contains(reference.BuildingId, shipped));
    }

    private static (int Cx, int Cy) FindFirstRoadChunk(
        Genelife.Map.Generation.Roads.RoadNetworkModel roads, MapBounds bounds)
    {
        var columns = MapChunkProtocol.ChunksPerSide(bounds.MaxX - bounds.MinX + 1);
        var rows = MapChunkProtocol.ChunksPerSide(bounds.MaxY - bounds.MinY + 1);

        for (var cy = 0; cy < rows; cy++)
        {
            for (var cx = 0; cx < columns; cx++)
            {
                var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(
                    cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);
                // BuiltUpperBound is bound-based and cheap: zero means the chunk cannot hold a road
                // tile, so the exact per-tile scan runs only on the handful of built chunks.
                if (roads.BuiltUpperBound(new MapBounds(minX, minY, maxX, maxY)) <= 0)
                    continue;

                for (var y = minY; y <= maxY; y++)
                {
                    for (var x = minX; x <= maxX; x++)
                    {
                        if (roads.IsRoadAt(x, y))
                            return (cx, cy);
                    }
                }
            }
        }

        throw new InvalidOperationException("the generated world contains no road tiles at all");
    }

    private static (int Cx, int Cy) FindFirstOpenChunk(
        Genelife.Map.Generation.Roads.RoadNetworkModel roads, MapBounds bounds, int skipCx, int skipCy)
    {
        var columns = MapChunkProtocol.ChunksPerSide(bounds.MaxX - bounds.MinX + 1);
        var rows = MapChunkProtocol.ChunksPerSide(bounds.MaxY - bounds.MinY + 1);

        for (var cy = 0; cy < rows; cy++)
        {
            for (var cx = 0; cx < columns; cx++)
            {
                if (cx == skipCx && cy == skipCy)
                    continue;

                var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(
                    cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);
                var (openMinX, openMinY, openMaxX, openMaxY) = (minX, minY, maxX, maxY);
                var hasRoad = false;
                for (var y = openMinY; y <= openMaxY && !hasRoad; y++)
                {
                    for (var x = openMinX; x <= openMaxX; x++)
                    {
                        if (roads.IsRoadAt(x, y))
                        {
                            hasRoad = true;
                            break;
                        }
                    }
                }

                if (!hasRoad)
                    return (cx, cy);
            }
        }

        throw new InvalidOperationException("every chunk of the world carries a road tile");
    }

    private static TileFlags ParseFlags(string flags)
    {
        var bits = TileFlags.None;
        foreach (var raw in flags.Split(','))
        {
            var name = raw.Trim();
            if (name.Length == 0 || name == nameof(TileFlags.None))
                continue;
            bits |= Enum.Parse<TileFlags>(name);
        }

        return bits;
    }
}
