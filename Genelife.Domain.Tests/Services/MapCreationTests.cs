using Genelife.Api.Commands;
using Genelife.Api.DTOs;
using Genelife.Api.Persistence;
using Genelife.Api.Services;

namespace Genelife.UnitTests.Services;

/// <summary>
/// Covers the destructive world reset orchestration: a new map, a fresh
/// population, recreated player genoses and replication-compatible ticking.
/// </summary>
public class MapCreationTests
{
    private static CreateMapRequest Request(
        int seed = 2,
        int population = 0,
        bool confirm = true,
        int? adults = null,
        int? children = null) =>
        new(seed, 128, 128, population, seed, adults, children, confirm);

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task CreateMap_replaces_the_layout_and_bumps_the_map_version()
    {
        using var manager = new SimulationManager(new SimulationEngine(), new InMemorySnapshotStore());
        manager.StartSimulation();

        var before = manager.GetMapStatus();
        var result = await manager.CreateMap(Request(seed: 9), Array.Empty<string>(), "test");

        Assert.True(manager.HasMap);
        Assert.True(manager.IsRunning);
        Assert.Equal(9, result.Seed);
        Assert.Equal(9, manager.GetMapStatus().Seed);
        Assert.True(result.Version > before.Version);
        Assert.True(result.LayoutVersion >= 1);
        Assert.Equal(128, result.Width);
        Assert.Equal(128, result.Height);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task CreateMap_starts_a_fresh_world_at_tick_zero()
    {
        var engine = new SimulationEngine();
        using var manager = new SimulationManager(engine, new InMemorySnapshotStore());
        manager.StartSimulation();

        // Advance the old world so a carried-over clock would be visible at create.
        engine.Tick(1f / 20f);
        engine.Tick(1f / 20f);
        Assert.True(engine.CurrentTick > 0);

        var result = await manager.CreateMap(Request(seed: 3), Array.Empty<string>(), "test");

        // The world's clock is its AGE, not the server's uptime: a fresh world
        // starts at the world epoch, never at the previous world's tick.
        Assert.Equal(SimulationEngine.WorldEpoch, engine.CurrentTick);
        Assert.Equal(SimulationEngine.WorldEpoch, result.StartTick);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task CreateMap_scopes_the_snapshot_journal_to_the_new_world()
    {
        var store = new InMemorySnapshotStore();
        using var manager = new SimulationManager(new SimulationEngine(), store);
        manager.StartSimulation();

        var result = await manager.CreateMap(Request(seed: 3, population: 10), Array.Empty<string>(), "test");

        // The replaced world's snapshots are dropped, then the fresh world is saved
        // at its start tick - so the store's highest-tick restore cannot resurrect
        // the replaced world once the clock restarts at 0.
        Assert.True(store.Cleared);
        Assert.NotNull(store.LastSaved);
        Assert.Equal(result.StartTick, store.LastSaved!.Tick);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task CreateMap_generates_buildings_and_population()
    {
        using var manager = new SimulationManager(new SimulationEngine(), new InMemorySnapshotStore());
        manager.StartSimulation();

        var result = await manager.CreateMap(Request(seed: 4, population: 40), Array.Empty<string>(), "test");

        Assert.True(result.Buildings > 0);
        Assert.True(result.Population > 0);
        Assert.Equal(0, result.Players);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task CreateMap_recreates_player_characters()
    {
        var engine = new SimulationEngine();
        using var manager = new SimulationManager(engine, new InMemorySnapshotStore());
        manager.StartSimulation();

        var result = await manager.CreateMap(
            Request(seed: 5, population: 20),
            new[] { "alice", "bob" },
            "test");

        Assert.Equal(2, result.Players);
        Assert.NotEqual(0ul, engine.GetPlayerGenosNetworkId("alice"));
        Assert.NotEqual(0ul, engine.GetPlayerGenosNetworkId("bob"));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task CreateMap_requires_confirmation_when_a_map_exists()
    {
        using var manager = new SimulationManager(new SimulationEngine(), new InMemorySnapshotStore());
        manager.StartSimulation();
        var before = manager.GetMapStatus();

        await Assert.ThrowsAsync<WorldResetConfirmationRequiredException>(() =>
            manager.CreateMap(Request(confirm: false, seed: 15), Array.Empty<string>(), "test"));

        var after = manager.GetMapStatus();
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.Seed, after.Seed);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task CreateMap_with_zero_population_leaves_a_running_empty_map()
    {
        using var manager = new SimulationManager(new SimulationEngine(), new InMemorySnapshotStore());
        manager.StartSimulation();

        var result = await manager.CreateMap(Request(seed: 6, population: 0), Array.Empty<string>(), "test");

        Assert.Equal(0, result.Population);
        Assert.True(result.Buildings >= 0);
        Assert.True(manager.IsRunning);
        Assert.True(manager.HasMap);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task CreateMap_works_while_the_simulation_is_stopped()
    {
        using var manager = new SimulationManager(new SimulationEngine(), new InMemorySnapshotStore());
        manager.StartSimulation();
        manager.StopSimulation();

        var result = await manager.CreateMap(Request(seed: 7), Array.Empty<string>(), "test");

        Assert.True(manager.IsRunning);
        Assert.True(manager.HasMap);
        Assert.Equal(7, result.Seed);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task Pending_admin_commands_are_discarded_by_a_reset()
    {
        var engine = new SimulationEngine();
        using var manager = new SimulationManager(engine, new InMemorySnapshotStore());
        manager.StartSimulation();

        var command = new CreateGenosCommand(Guid.NewGuid(), "test", "Ghost", 30);
        engine.EnqueueAdminCommand(command);

        await manager.CreateMap(Request(seed: 8), Array.Empty<string>(), "test");
        engine.Tick(1f / 20f);

        Assert.Null(engine.GetCommandResult(command.CommandId));
    }

    private sealed class InMemorySnapshotStore : ISnapshotStore
    {
        public bool Cleared { get; private set; }
        public PersistedWorldState? LastSaved { get; private set; }

        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;

        public void Save(PersistedWorldState state) => LastSaved = state;

        public PersistedWorldState? LoadLatest() => null;

        public void Clear()
        {
            Cleared = true;
            LastSaved = null;
        }

        public Task DropAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
