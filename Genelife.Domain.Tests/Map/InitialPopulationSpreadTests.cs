using Arch.Core;
using Genelife.Api.DTOs;
using Genelife.Api.Persistence;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Components.Map;
using Genelife.Map;

namespace Genelife.UnitTests.Map;

/// <summary>
/// The world-generation rule for where a new genos is placed.
///
/// <para>
/// Regression for "agents spawn on 4 tiles at the world centre": the initial
/// population of a ruled 32000² world used to round-robin across the ~4 town
/// anchor tiles near the origin, so all 5,000 agents stood on four tiles and the
/// client's agent layer could not show individual markers on live data no matter
/// how correct the renderer was. The rule is now
/// <see cref="MapSpawner.FindScatteredTile"/> — a uniform deterministic scatter
/// over the whole extent (see its doc comment for the rationale).
/// </para>
/// </summary>
public class InitialPopulationSpreadTests
{
    private const int RuledExtent = 32000;
    private const int RuledPopulation = 5000;

    [Fact]
    public async Task Ruled_world_population_occupies_distinct_tiles_across_the_extent()
    {
        var engine = await BootAsync(RuledExtent, RuledExtent, RuledPopulation, seed: 76);

        var (count, distinctTiles, distinctLocations, minX, maxX, minY, maxY) = Measure(engine);

        Assert.Equal(RuledPopulation, count);

        // 1: the population is no longer collapsed. Every agent is on its own tile.
        Assert.Equal(RuledPopulation, distinctTiles);
        Assert.Equal(RuledPopulation, distinctLocations);

        // 2: and it is spread across the ruled extent, not parked at the origin.
        // A 32000² world has bounds [-16000..15999]; a spread population fills it.
        Assert.True(maxX - minX > RuledExtent / 2, $"x span was only {maxX - minX} tiles");
        Assert.True(maxY - minY > RuledExtent / 2, $"y span was only {maxY - minY} tiles");
    }

    [Fact]
    public async Task Every_placed_genos_stands_on_a_walkable_tile()
    {
        var engine = await BootAsync(2048, 2048, 900, seed: 11);

        engine.ExecuteWithWorld(world =>
        {
            var map = engine.MapContext!;
            var query = new QueryDescription().WithAll<GenName, Needs, CurrentAction, NetworkId, TilePosition>();
            var checkedAny = false;
            world.Query(in query, (Entity _, ref GenName __, ref Needs ___, ref CurrentAction ____,
                ref NetworkId _____, ref TilePosition tile) =>
            {
                checkedAny = true;
                Assert.True(map.Map.IsWalkable(tile.Tile), $"genos standing on non-walkable tile {tile.Tile}");
            });
            Assert.True(checkedAny, "no placed genoses to check");
            return 0;
        });
    }

    [Fact]
    public async Task Placement_is_deterministic_for_the_same_seed()
    {
        var a = await PositionsAsync(1024, 1024, 400, seed: 5);
        var b = await PositionsAsync(1024, 1024, 400, seed: 5);

        Assert.Equal(a, b);
    }

    [Fact]
    public void Scatter_is_a_pure_function_of_sequence_and_covers_the_extent()
    {
        using var world = World.Create();
        var map = MapContext.Generate(
            world,
            new MapOptions { Seed = 4, Width = 4096, Height = 4096 },
            new MapGenerationOptions { RoadSpacing = 10, WaterFraction = 0.02f });
        var bounds = map.Options.Bounds;

        var tiles = new HashSet<TileCoord>();
        for (ulong sequence = 1; sequence <= 1000; sequence++)
        {
            var first = MapSpawner.FindScatteredTile(map, sequence);
            Assert.Equal(first, MapSpawner.FindScatteredTile(map, sequence)); // pure
            Assert.True(map.Map.IsWalkable(first));                          // walkable
            Assert.True(bounds.Contains(first));                             // in bounds
            tiles.Add(first);
        }

        // Distinct sequences land on distinct tiles (collisions are rare by design).
        Assert.True(tiles.Count > 990, $"only {tiles.Count} distinct tiles for 1000 sequences");

        // And they reach both halves of the map, i.e. it is a scatter, not a cluster.
        Assert.Contains(tiles, t => t.X < 0);
        Assert.Contains(tiles, t => t.X >= 0);
        Assert.Contains(tiles, t => t.Y < 0);
        Assert.Contains(tiles, t => t.Y >= 0);
    }

    private static async Task<SimulationEngine> BootAsync(int width, int height, int population, int seed)
    {
        var engine = new SimulationEngine();
        var manager = new SimulationManager(engine, new InMemorySnapshotStore());
        manager.StartSimulation();
        await manager.CreateMap(
            new CreateMapRequest(seed, width, height, population, seed, null, null, true),
            Array.Empty<string>(),
            "test");
        return engine;
    }

    private static async Task<HashSet<(int, int)>> PositionsAsync(int width, int height, int population, int seed)
    {
        var engine = await BootAsync(width, height, population, seed);
        return engine.ExecuteWithWorld(world =>
        {
            var tiles = new HashSet<(int, int)>();
            var query = new QueryDescription().WithAll<GenName, Needs, CurrentAction, NetworkId, TilePosition>();
            world.Query(in query, (Entity _, ref GenName __, ref Needs ___, ref CurrentAction ____,
                ref NetworkId _____, ref TilePosition tile) => tiles.Add((tile.Tile.X, tile.Tile.Y)));
            return tiles;
        });
    }

    private static (int count, int distinctTiles, int distinctLocations, int minX, int maxX, int minY, int maxY)
        Measure(SimulationEngine engine) => engine.ExecuteWithWorld(world =>
    {
        var tiles = new HashSet<(int, int)>();
        var locations = new HashSet<(float, float)>();
        int minX = int.MaxValue, maxX = int.MinValue, minY = int.MaxValue, maxY = int.MinValue;
        var count = 0;
        var query = new QueryDescription().WithAll<GenName, Needs, CurrentAction, NetworkId>();
        world.Query(in query, (Entity entity, ref GenName _, ref Needs _, ref CurrentAction _, ref NetworkId __) =>
        {
            count++;
            if (world.TryGet<TilePosition>(entity, out var tile))
            {
                tiles.Add((tile.Tile.X, tile.Tile.Y));
                minX = Math.Min(minX, tile.Tile.X); maxX = Math.Max(maxX, tile.Tile.X);
                minY = Math.Min(minY, tile.Tile.Y); maxY = Math.Max(maxY, tile.Tile.Y);
            }
            if (world.TryGet<Location>(entity, out var location))
                locations.Add((location.Position.X, location.Position.Y));
        });
        return (count, tiles.Count, locations.Count, minX, maxX, minY, maxY);
    });

    private sealed class InMemorySnapshotStore : ISnapshotStore
    {
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Save(PersistedWorldState state) { }
        public PersistedWorldState? LoadLatest() => null;
    }
}
