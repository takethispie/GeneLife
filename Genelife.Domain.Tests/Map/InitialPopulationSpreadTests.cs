using Arch.Core;
using Genelife.Api.DTOs;
using Genelife.Api.Persistence;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Components.Map;
using Genelife.Map;

namespace Genelife.UnitTests.Map;

/// <summary>
/// The world-generation rule for where a new genos is placed — the population
/// distribution.
///
/// <para>
/// The rule is a <b>settlement model</b> (<see cref="MapSpawner.FindSettlementTile"/>):
/// agents cluster into compact towns, the largest of which (the capital) is centred
/// on the world origin, the client's default view. This replaces both earlier,
/// wrong-in-opposite-ways rules — the 4-tile town anchor and the uniform scatter
/// over the whole extent (`t_a145b977`) — and is the regression for the acceptance
/// that the client's default view at the city shows individual agent markers.
/// </para>
/// </summary>
public class InitialPopulationSpreadTests
{
    private static readonly int RuledExtent = MapOptions.Default.Width;
    private const int RuledPopulation = 5000;

    // The client's default view (Godot desktop client, 1080p at zoom 0.75): ~80×45
    // tiles centred on the world origin.
    private const int DefaultHalfW = 40;
    private const int DefaultHalfH = 22;

    /// <summary>
    /// <b>Scenario, not fast loop:</b> "the ruled world" is the product extent (16,000², 5,000 lives),
    /// which is minutes of CPU since generation became eager (PR #339). The assertion is about that
    /// world, so it is tagged and opted in rather than shrunk.
    /// </summary>
    [Fact(Timeout = TestTimeouts.Scenario)]
    [Trait("Category", "Scenario")]
    public async Task Ruled_world_population_occupies_distinct_tiles_in_settlements()
    {
        var engine = await BootAsync(RuledExtent, RuledExtent, RuledPopulation, seed: 76, allowProductExtent: true);

        var tiles = Tiles(engine);

        // 1: the population is not collapsed. Nearly every agent is on its own tile
        // (the few shared tiles are ordinary birthday collisions inside a compact town,
        // and the client's cluster rule draws them as one dot — never a 4-tile blob).
        var distinct = tiles.Distinct().Count();
        Assert.True(distinct >= 4900, $"only {distinct}/{RuledPopulation} distinct tiles");
        Assert.Equal(RuledPopulation, tiles.Count);

        // 2: and it is clustered — a majority of the population lives in the capital,
        // the town centred on the world origin. (It is NOT smeared across the extent.)
        var capital = tiles.Count(t => InDisc(t, 0, 0, MapSpawner.CapitalRadius));
        Assert.True(capital > RuledPopulation / 2,
            $"only {capital}/{RuledPopulation} agents were in the capital");
    }

    /// <summary>
    /// <b>Scenario, not fast loop</b> for the same reason as
    /// <see cref="Ruled_world_population_occupies_distinct_tiles_in_settlements"/>: the view being
    /// asserted is a window on the product-extent world.
    /// </summary>
    [Fact(Timeout = TestTimeouts.Scenario)]
    [Trait("Category", "Scenario")]
    public async Task The_clients_default_view_at_the_city_is_dense_with_individual_markers()
    {
        var engine = await BootAsync(RuledExtent, RuledExtent, RuledPopulation, seed: 76, allowProductExtent: true);

        var tiles = Tiles(engine);

        // The acceptance criterion that matters: a screen at the city must hold a
        // readable density of agents, not 0–3. The bug was a screen holding ~2.
        var inView = tiles.Count(t =>
            t.X >= -DefaultHalfW && t.X <= DefaultHalfW - 1 &&
            t.Y >= -DefaultHalfH && t.Y <= DefaultHalfH - 1);

        Assert.True(inView >= 20,
            $"the default view at the city held only {inView} agents");
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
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

    [Fact(Timeout = TestTimeouts.Scenario)]
    public async Task Placement_is_deterministic_for_the_same_seed()
    {
        var a = await PositionsAsync(1024, 1024, 400, seed: 5);
        var b = await PositionsAsync(1024, 1024, 400, seed: 5);

        Assert.Equal(a, b);
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Settlement_placement_is_a_pure_function_that_stays_in_a_settlement()
    {
        using var world = World.Create();
        var map = MapContext.Generate(
            world,
            new MapOptions { Seed = 4, Width = 4096, Height = 4096 },
            new MapGenerationOptions { RoadSpacing = 10, WaterFraction = 0.02f });
        var bounds = map.Options.Bounds;

        var tiles = new HashSet<TileCoord>();
        var capital = 0;
        for (ulong sequence = 1; sequence <= 1000; sequence++)
        {
            var first = MapSpawner.FindSettlementTile(map, sequence);
            Assert.Equal(first, MapSpawner.FindSettlementTile(map, sequence)); // pure
            Assert.True(map.Map.IsWalkable(first));                          // walkable
            Assert.True(bounds.Contains(first));                             // in bounds
            tiles.Add(first);

            if (InDisc((first.X, first.Y), 0, 0, MapSpawner.CapitalRadius))
                capital++;
        }

        // Distinct sequences land on distinct tiles (collisions are rare by design).
        Assert.True(tiles.Count > 985, $"only {tiles.Count} distinct tiles for 1000 sequences");

        // ~60% of the draw is in the capital; the rest is in the satellites — never a
        // uniform smear and never a single point.
        Assert.True(capital > 400 && capital < 800, $"capital held {capital}/1000 (expected ~600)");
    }

    // ── helpers ────────────────────────────────────────────────────────────────

    private static bool InDisc((int X, int Y) tile, int cx, int cy, int radius)
    {
        var dx = tile.X - cx;
        var dy = tile.Y - cy;
        return dx * dx + dy * dy <= radius * radius;
    }

    private static List<(int X, int Y)> Tiles(SimulationEngine engine) =>
        engine.ExecuteWithWorld(world =>
        {
            var tiles = new List<(int X, int Y)>();
            var query = new QueryDescription().WithAll<GenName, Needs, CurrentAction, NetworkId>();
            world.Query(in query, (Entity entity, ref GenName _, ref Needs _, ref CurrentAction _, ref NetworkId __) =>
            {
                if (world.TryGet<TilePosition>(entity, out var tile))
                    tiles.Add((tile.Tile.X, tile.Tile.Y));
            });
            return tiles;
        });

    private static async Task<SimulationEngine> BootAsync(
        int width, int height, int population, int seed, bool allowProductExtent = false)
    {
        var engine = new SimulationEngine { AllowProductExtent = allowProductExtent };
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

    private sealed class InMemorySnapshotStore : ISnapshotStore
    {
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Save(PersistedWorldState state) { }
        public PersistedWorldState? LoadLatest() => null;
        public void Clear() { }

        public Task DropAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
