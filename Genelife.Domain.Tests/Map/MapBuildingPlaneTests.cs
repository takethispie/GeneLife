using System.Text.Json;
using Arch.Core;
using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Housing;
using Genelife.Map;

namespace Genelife.UnitTests.Map;

/// <summary>
/// Guards the two-channel map seam (card t_6090bf22): Layer A's sparse building-id plane on every
/// chunk, and the per-building revision that invalidates one Layer B detail record without purging
/// the chunk cache.
/// </summary>
public class MapBuildingPlaneTests
{
    private static SimulationEngine NewEngine()
    {
        var engine = new SimulationEngine();
        engine.Initialize();
        return engine;
    }

    private static void Populate(SimulationEngine engine)
    {
        HousingBootstrap.CreateStock(engine.World!, engine.Economy!, 0, map: engine.MapContext!);
    }

    /// <summary>
    /// The plane is one entry per BUILDING, never null, and its chunk-local tile index points at
    /// the building's own anchor — the transform the client's <c>OccupancyPlane.Decode</c> applies.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Every_chunk_publishes_a_sparse_plane_of_its_anchored_buildings()
    {
        using var engine = NewEngine();
        Populate(engine);
        var map = engine.MapContext!;
        var bounds = map.Options.Bounds;
        var columns = MapChunkProtocol.ChunksPerSide(bounds.MaxX - bounds.MinX + 1);
        var rows = MapChunkProtocol.ChunksPerSide(bounds.MaxY - bounds.MinY + 1);

        var batch = engine.BuildMapChunks(0, 0, columns - 1, rows - 1)!;
        Assert.Equal(columns * rows, batch.Chunks.Count);

        var placementsByChunk = new Dictionary<(int, int), int>();
        foreach (var placement in map.Map.Placements.Values)
        {
            var address = MapChunkProtocol.TileToChunk(
                placement.Anchor.X, placement.Anchor.Y, bounds.MinX, bounds.MinY);
            placementsByChunk[address] = placementsByChunk.GetValueOrDefault(address) + 1;
        }

        var entries = 0;
        foreach (var chunk in batch.Chunks)
        {
            // null is "this server does not publish a plane"; this server DOES, so a chunk with no
            // buildings must carry an EMPTY list, which the client treats as authoritative.
            Assert.NotNull(chunk.BuildingIds);
            Assert.Equal(placementsByChunk.GetValueOrDefault((chunk.Cx, chunk.Cy)), chunk.BuildingIds!.Count);

            var seen = new HashSet<int>();
            foreach (var reference in chunk.BuildingIds!)
            {
                Assert.InRange(reference.TileIndex, 0, MapChunkProtocol.ChunkSize * MapChunkProtocol.ChunkSize - 1);
                Assert.True(seen.Add(reference.TileIndex), $"two buildings share tile {reference.TileIndex}");
                Assert.NotEqual(0UL, reference.BuildingId);

                Assert.True(map.Map.TryGetPlacement(new NetworkId(reference.BuildingId), out var placement));
                var (minX, minY, _, _) = MapChunkProtocol.ChunkTileBounds(
                    chunk.Cx, chunk.Cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);
                Assert.Equal(
                    (placement.Anchor.Y - minY) * MapChunkProtocol.ChunkSize + (placement.Anchor.X - minX),
                    reference.TileIndex);
                entries++;
            }
        }

        Assert.True(entries > 0, "the populated world published no building ids at all");
        Assert.Equal(map.Map.Placements.Count, entries);
    }

    /// <summary>The acceptance bound: a plane costs no more than 64 bytes of verbose JSON per building.</summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Chunk_plane_is_no_more_than_64_bytes_per_building()
    {
        using var engine = NewEngine();
        Populate(engine);
        var map = engine.MapContext!;
        var bounds = map.Options.Bounds;
        var columns = MapChunkProtocol.ChunksPerSide(bounds.MaxX - bounds.MinX + 1);
        var rows = MapChunkProtocol.ChunksPerSide(bounds.MaxY - bounds.MinY + 1);

        var batch = engine.BuildMapChunks(0, 0, columns - 1, rows - 1)!;
        var option = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        var checkedChunks = 0;
        foreach (var chunk in batch.Chunks)
        {
            var plane = chunk.BuildingIds!;
            Assert.NotNull(plane);
            if (plane.Count == 0)
                continue;

            checkedChunks++;
            var bytes = JsonSerializer.Serialize(plane, option).Length;
            Assert.True(
                bytes <= 64 * plane.Count,
                $"chunk({chunk.Cx},{chunk.Cy}) plane is {bytes} B for {plane.Count} buildings " +
                $"({bytes / (double)plane.Count:F1} B/building)");
        }

        Assert.True(checkedChunks > 0, "no chunk in the populated world carried a building");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Plane_is_byte_stable_for_a_spec_and_address()
    {
        using var engine = NewEngine();
        Populate(engine);

        var first = JsonSerializer.Serialize(engine.BuildMapChunks(0, 0, 3, 3));
        var second = JsonSerializer.Serialize(engine.BuildMapChunks(0, 0, 3, 3));
        Assert.Equal(first, second);
    }

    /// <summary>
    /// Two quiet reads agree; a read after an attribute write moves the revision. That is the whole
    /// contract: a client replaces its cached detail exactly when the int changes.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_detail_revision_moves_when_an_attribute_is_written()
    {
        using var engine = NewEngine();
        Populate(engine);

        var propertyId = engine.MapContext!.Map.Placements
            .Where(pair => pair.Value.Kind == BuildingKind.Residential)
            .Select(pair => pair.Key.Value)
            .First();

        var before = engine.BuildMapBuilding(propertyId)!;
        Assert.True(before.Revision > 0, "the server must publish a real revision, never 0");

        var quiet = engine.BuildMapBuilding(propertyId)!;
        Assert.Equal(before.Revision, quiet.Revision);

        Assert.True(engine.TryGetEntity(new NetworkId(propertyId), out var entity));
        engine.ExecuteWithWorld(world =>
        {
            var property = world.Get<Property>(entity);
            property.Name = property.Name + " (renamed)";
            world.Get<Property>(entity) = property;
            return true;
        });

        var after = engine.BuildMapBuilding(propertyId)!;
        Assert.True(
            after.Revision > before.Revision,
            $"revision did not move across an attribute write ({before.Revision} -> {after.Revision})");
        Assert.Contains("(renamed)", after.Name);
    }

    /// <summary>
    /// A write to an attribute the DTO does not carry yet (condition here; floors/residents when they
    /// land) still moves the revision: the fingerprint covers the component, not the payload.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_revision_moves_for_an_attribute_that_is_not_on_the_wire_yet()
    {
        using var engine = NewEngine();
        Populate(engine);

        var propertyId = engine.MapContext!.Map.Placements
            .Where(pair => pair.Value.Kind == BuildingKind.Residential)
            .Select(pair => pair.Key.Value)
            .First();

        var before = engine.BuildMapBuilding(propertyId)!;
        Assert.True(engine.TryGetEntity(new NetworkId(propertyId), out var entity));
        engine.ExecuteWithWorld(world =>
        {
            var property = world.Get<Property>(entity);
            property.Condition = property.Condition > 0.5f ? 0.25f : 0.75f;
            world.Get<Property>(entity) = property;
            return true;
        });

        var after = engine.BuildMapBuilding(propertyId)!;
        Assert.True(
            after.Revision > before.Revision,
            $"a condition-only write did not move the revision ({before.Revision} -> {after.Revision})");
    }

    /// <summary>
    /// The batch detail build answers request order, skips unknown ids and collapses duplicates —
    /// the shape the endpoint's `?ids=` read relies on.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Batch_detail_skips_unknown_ids_and_preserves_request_order()
    {
        using var engine = NewEngine();
        Populate(engine);

        var ids = engine.MapContext!.Map.Placements.Keys
            .Select(id => id.Value)
            .OrderBy(value => value)
            .Take(3)
            .ToList();

        var batch = engine.BuildMapBuildings(new[] { ids[2], 987_654_321UL, ids[0], ids[0] });

        Assert.Equal(new[] { ids[2], ids[0] }, batch.Select(building => building.NetworkId));
        Assert.All(batch, building => Assert.True(building.Revision > 0));
    }
}
