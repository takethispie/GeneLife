using Genelife.Api.DTOs;
using Genelife.Api.Persistence;
using Genelife.Api.Services;

namespace Genelife.UnitTests.Services;

/// <summary>
/// A world is created WITH its content (PO ruling, t_2f5f2dff): starting builds the map
/// AND the population on it. #179 refused a population-less start with
/// <c>409 no_population</c>; that refusal is gone.
/// <para>
/// These run the real engine without the simulation loop, so the world's age is
/// observable exactly — population generation must not advance it (t_24c319ad).
/// </para>
/// </summary>
public class SimulationStartTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Resolve_is_one_rule_for_every_creation_path()
    {
        // Absent count (POST /api/simulation/start has no body): the world's default.
        Assert.Equal(WorldPopulation.Default, WorldPopulation.Resolve(null));

        // An explicit count is honoured as given — including an explicit zero, which is
        // an admin asking for an empty world (POST /api/map/create).
        Assert.Equal(64, WorldPopulation.Resolve(64));
        Assert.Equal(0, WorldPopulation.Resolve(0));

        // Above the ceiling the map-create endpoint rejects the request; the resolution
        // itself never hands the generator more than the world allows.
        Assert.Equal(WorldPopulation.Maximum, WorldPopulation.Resolve(WorldPopulation.Maximum + 1));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Start_creates_the_worlds_population_at_tick_zero()
    {
        var engine = new SimulationEngine();
        using var manager = new SimulationManager(engine, new InMemorySnapshotStore());

        manager.StartSimulation();

        Assert.True(manager.IsRunning);
        Assert.True(manager.HasMap);
        Assert.Equal(WorldPopulation.Default, manager.LivingPopulation);

        // A fresh populated world still starts at tick 0: creating its people is
        // content, not elapsed time (t_24c319ad).
        Assert.Equal(0, engine.CurrentTick);
        Assert.Equal(SimulationEngine.WorldEpoch, manager.LastWorldStartTick);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Start_creates_the_requested_population()
    {
        var engine = new SimulationEngine();
        using var manager = new SimulationManager(engine, new InMemorySnapshotStore());

        manager.StartSimulation(population: 64);

        Assert.Equal(64, manager.LivingPopulation);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Start_after_a_stopped_world_does_not_inherit_its_clock()
    {
        var engine = new SimulationEngine();
        using var manager = new SimulationManager(engine, new InMemorySnapshotStore());

        manager.StartSimulation(population: 64);
        engine.Tick(1f / 20f);
        engine.Tick(1f / 20f);
        Assert.True(engine.CurrentTick > 0);

        manager.StopSimulation();
        manager.StartSimulation(population: 64);

        // The rebuilt world's clock is its own age, not the replaced world's tick — and
        // creating its population does not advance it either.
        Assert.Equal(SimulationEngine.WorldEpoch, engine.CurrentTick);
        Assert.Equal(SimulationEngine.WorldEpoch, manager.LastWorldStartTick);
        Assert.Equal(64, manager.LivingPopulation);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Start_without_a_population_is_never_silent_about_an_empty_world()
    {
        var engine = new SimulationEngine();
        using var manager = new SimulationManager(engine, new InMemorySnapshotStore());

        // population: 0 is the only way to get a map with no people out of start, and it
        // is a deliberate request: the world is served, and the hazard #179 identified
        // (0 genoses looks healthy and is not) is signalled loudly instead of refused.
        manager.StartSimulation(population: 0);

        Assert.True(manager.IsRunning);
        Assert.True(manager.HasMap);
        Assert.Equal(0, manager.LivingPopulation);
        Assert.Equal(1, manager.EmptyPopulationWarnings);
        Assert.NotNull(manager.LastEmptyPopulationWarning);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task Boot_serves_a_saved_empty_world_loudly_rather_than_inventing_people()
    {
        var store = new InMemorySnapshotStore
        {
            // A world that was saved with a map and nobody in it: the population went
            // extinct (a legitimate world state) or was created empty by an admin.
            // Schema 19 requires the explicit save shape — a bare signature is not a world.
            Latest = new PersistedWorldState
            {
                SchemaVersion = PersistedWorldState.CurrentSchemaVersion,
                Map = CreateSavedMap()
            }
        };
        var engine = new SimulationEngine();
        using var manager = new SimulationManager(engine, store);

        await manager.StartAsync(CancellationToken.None);

        // Boot's decision (t_2f5f2dff): populating is the explicit act of starting or
        // creating a world, so boot does NOT invent people into the saved world —
        // auto-populating here would silently resurrect a world that went extinct. What
        // it must not do is stay quiet: the hazard #179 identified (0 genoses looks
        // healthy and is not) is signalled by a warning log + counter, not a refusal.
        Assert.True(manager.IsRunning);
        Assert.True(manager.HasMap);
        Assert.Equal(0, manager.LivingPopulation);
        Assert.Equal(1, manager.EmptyPopulationWarnings);
        Assert.NotNull(manager.LastEmptyPopulationWarning);

        // ...and an explicit start then creates the world's content (the population),
        // which is what the PO ruled a world creation must do.
        manager.StopSimulation();
        manager.StartSimulation(population: 64);
        Assert.Equal(64, manager.LivingPopulation);
    }

    /// <summary>
    /// A minimal but <b>valid</b> schema-19 map: explicit spec, generator identity, canonical
    /// signature and its field digests, empty store. A spec-only shell would be refused by
    /// <c>PersistedMapCodec</c>, which is the point of the explicit spec.
    /// </summary>
    private static PersistedMap CreateSavedMap()
    {
        var options = new Genelife.Map.MapOptions { Width = 256, Height = 256, Seed = 1 };
        var generation = Genelife.Map.MapGenerationOptions.Default;
        return new PersistedMap
        {
            Width = options.Width,
            Height = options.Height,
            Seed = options.Seed,
            SpecVersion = options.Version,
            Spec = PersistedMapSpec.From(generation),
            GeneratorVersion = Genelife.Map.MapGenerator.GeneratorVersion,
            PassManifest = Genelife.Map.MapGenerator.ComputePassManifest(),
            CanonicalSignature = Genelife.Map.MapGenerator.ComputeSignature(options, generation),
            SpecFieldDigests = new Dictionary<string, string>(
                Genelife.Map.MapGenerator.SpecFieldDigests(options, generation), StringComparer.Ordinal)
        };
    }

    private sealed class InMemorySnapshotStore : ISnapshotStore
    {
        public PersistedWorldState? Latest { get; set; }

        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;

        public void Save(PersistedWorldState state) => Latest = state;

        public PersistedWorldState? LoadLatest() => Latest;

        public void Clear() => Latest = null;

        public Task DropAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
