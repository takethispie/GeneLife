using Arch.Core;
using Genelife.Api.DTOs;
using Genelife.Api.Persistence;
using Genelife.Api.Services;
using Genelife.Api.Snapshots;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Map;
using Genelife.Enums;
using Genelife.Housing;
using Genelife.Map;
using Genelife.Values;

namespace Genelife.UnitTests.Map;

public class MapFoundationTests
{
    private static MapContext SmallMap(World world, int seed = 7) =>
        MapContext.Generate(
            world,
            new MapOptions { Seed = seed, Width = 64, Height = 64 },
            new MapGenerationOptions { RoadSpacing = 10, WaterFraction = 0.01f });

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Generator_is_deterministic_for_the_same_seed()
    {
        var generator = new MapGenerator();
        var options = new MapOptions { Seed = 42, Width = 64, Height = 64 };
        var first = generator.Generate(options);
        var second = generator.Generate(options);

        Assert.Equal(first.CanonicalSignature, second.CanonicalSignature);
        Assert.Equal(first.Lots.Count, second.Lots.Count);
        Assert.Equal(first.SpawnPoints, second.SpawnPoints);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Generator_varies_with_the_seed()
    {
        var generator = new MapGenerator();
        var first = generator.Generate(new MapOptions { Seed = 1, Width = 64, Height = 64 });
        var second = generator.Generate(new MapOptions { Seed = 2, Width = 64, Height = 64 });

        Assert.NotEqual(first.CanonicalSignature, second.CanonicalSignature);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Placement_reserves_footprint_and_rejects_overlap()
    {
        using var world = World.Create();
        var map = SmallMap(world);
        var property = world.Create(
            new Property("Test", "Central", Entity.Null, 10, 0.8f, 0.5f, Money.FromUnits(10m)),
            new NetworkId(10));

        var result = map.Placement.TryPlace(
            property,
            new NetworkId(10),
            BuildingKind.Residential,
            new Footprint(4, 3),
            "Central");

        Assert.True(result.Success, result.Message);
        Assert.True(map.Map.TryGetPlacement(new NetworkId(10), out var placed));
        Assert.Equal(12, placed.Tiles().Count());

        var second = world.Create(
            new Property("Test 2", "Central", Entity.Null, 10, 0.8f, 0.5f, Money.FromUnits(10m)),
            new NetworkId(11));
        var overlap = map.Placement.TryPlace(
            second,
            new NetworkId(11),
            BuildingKind.Residential,
            new Footprint(4, 3),
            "Central",
            desiredAnchor: placed.Anchor);

        Assert.False(overlap.Success);
        Assert.Equal(PlacementError.Occupied, overlap.Error);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Pathfinder_routes_around_a_building()
    {
        using var world = World.Create();
        var map = SmallMap(world);
        map.Map.Place(
            new NetworkId(99),
            BuildingKind.Office,
            new Footprint(1, 1),
            new TileCoord(3, 0),
            new TileCoord(3, 1));

        var path = TilePathfinder.FindPath(map.Map, new TileCoord(0, 0), new TileCoord(6, 0));

        Assert.NotNull(path);
        Assert.DoesNotContain(new TileCoord(3, 0), path);
        Assert.Equal(new TileCoord(6, 0), path![^1]);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Pathfinder_caps_expansions_when_no_path_is_within_budget()
    {
        // The reported iteration count is the caller's per-tick work budget, so a
        // search that cannot reach its target must actually stop at it. Bounding
        // only the g-score let an unreachable target expand every tile within a
        // Manhattan cost of maxLength (O(maxLength^2) nodes) — at world scale
        // that was ~1e8 nodes and ~20 GB allocated in one tick.
        using var world = World.Create();
        var map = MapContext.Generate(
            world,
            new MapOptions { Seed = 7, Width = 512, Height = 512 },
            new MapGenerationOptions { RoadSpacing = 8, WaterFraction = 0f });

        const int budget = 200;
        var path = TilePathfinder.FindPath(
            map.Map,
            new TileCoord(0, 0),
            new TileCoord(500, 500),
            budget,
            out var iterations);

        Assert.Null(path);
        Assert.True(iterations <= budget, $"expanded {iterations} nodes for a budget of {budget}");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Aoi_keeps_the_players_own_genos_outside_the_viewport()
    {
        var snapshot = new WorldSnapshot(
            10,
            2,
            new List<GenosStatus>
            {
                new() { NetworkId = 1, TileX = 0, TileY = 0 },
                new() { NetworkId = 2, TileX = 100, TileY = 100 }
            },
            new List<CompanyStatus>());

        var filtered = AoiFilter.FilterSnapshotByViewport(snapshot, new Viewport(0, 0, 5), alwaysIncludeGenos: 2);

        Assert.Equal(2, filtered.Genoses.Count);
        Assert.Contains(filtered.Genoses, genos => genos.NetworkId == 2);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Bootstrap_creates_placements_and_restore_preserves_them()
    {
        using var engine = new SimulationEngine();
        engine.Initialize();
        var world = engine.World!;
        var map = engine.MapContext!;

        HousingBootstrap.CreateStock(world, engine.Economy!, 0, map: map);
        var state = engine.CaptureState(engine.NetworkIds);

        Assert.NotEmpty(state.Placements);
        // Schema v17 persists the world as its generator spec, not its tiles.
        Assert.False(string.IsNullOrEmpty(state.Map.CanonicalSignature));
        Assert.Equal(map.Options.Width, state.Map.Width);
        Assert.Equal(map.Options.Height, state.Map.Height);

        using var restored = new SimulationEngine();
        restored.Restore(state, new LoadedEntityState(), restored.NetworkIds);

        Assert.Equal(state.Placements.Count, restored.MapContext!.Map.Placements.Count);
        Assert.Equal(state.Map.Version, restored.MapContext.Map.Version);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_persisted_world_keeps_its_own_extent_not_the_config_default()
    {
        // Save-compat: a world that persisted its own extent must keep running at that
        // extent even though MapOptions.Default is 16000 and a fresh engine's placeholder
        // is the 256-tile scaffold. Restore rebuilds the map from the persisted SPEC
        // (state.Map.Width/Height), never from the config default, so a save is never
        // silently reinterpreted at another size.
        const int legacyExtent = 512; // differs from both the scaffold and the product default

        using var engine = new SimulationEngine
        {
            MapOptions = new MapOptions { Seed = 1, Width = legacyExtent, Height = legacyExtent }
        };
        engine.Initialize();
        var state = engine.CaptureState(engine.NetworkIds);

        Assert.Equal(legacyExtent, state.Map.Width);
        Assert.Equal(legacyExtent, state.Map.Height);

        using var restored = new SimulationEngine(); // fresh engine: MapOptions.Scaffold
        restored.Restore(state, new LoadedEntityState(), restored.NetworkIds);

        Assert.NotEqual(MapOptions.Default.Width, restored.MapContext!.Options.Width);
        Assert.Equal(legacyExtent, restored.MapContext.Options.Width);
        Assert.Equal(legacyExtent, restored.MapContext.Options.Height);
    }
}
