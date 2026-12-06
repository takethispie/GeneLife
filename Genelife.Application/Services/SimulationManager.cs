using Genelife.Api.DTOs;
using Genelife.Api.Persistence;
using Genelife.Api.Repositories;
using Genelife.Components.Gen;
using Genelife.Messages.Events;
using Genelife.Map;
using Genelife.Map.Store.Commands;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace Genelife.Api.Services;

public class SimulationManager : IHostedService, IDisposable
{
    private readonly SimulationEngine engine;
    private readonly ISnapshotStore store;
    private readonly IMapPlaneStore? mapPlaneStore;
    private readonly IWorldPersistence? worldPersistence;
    private readonly IWorldResetNotifier? worldResetNotifier;
    private readonly IWorldLoader? worldLoader;
    private readonly IWorldStoreReset? worldStoreReset;
    private readonly ILogger<SimulationManager>? logger;
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private PeriodicTimer? saveTimer;
    private CancellationTokenSource? saveCts;

    /// <summary>
    /// The lifecycle owner of the world. <paramref name="mapPlaneStore"/> is the world's stored tile plane
    /// (P1, <c>docs/plans/event-sourced-world-state.md</c> §5): this type writes it when the ground is
    /// created or changed and resolves it at boot so the engine decodes instead of generating. It is
    /// optional so a test or a host without Postgres can still stand a world up — such a host keeps the
    /// pre-P1 behaviour of generating the plane, and its saves are refused at boot by the plane checks
    /// rather than silently booting a world without terrain.
    /// </summary>
    public SimulationManager(SimulationEngine engine, ISnapshotStore store, IWorldPersistence? worldPersistence = null, ILogger<SimulationManager>? logger = null, IWorldResetNotifier? worldResetNotifier = null, IMapPlaneStore? mapPlaneStore = null, IWorldLoader? worldLoader = null, IWorldStoreReset? worldStoreReset = null)
    {
        this.engine = engine;
        this.store = store;
        this.mapPlaneStore = mapPlaneStore;
        this.worldPersistence = worldPersistence;
        this.logger = logger;
        this.worldResetNotifier = worldResetNotifier;
        this.worldLoader = worldLoader;
        this.worldStoreReset = worldStoreReset;
    }

    private NetworkIdRegistry networkIds => engine.NetworkIds;

    public bool IsRunning => engine.IsRunning;
    public bool HasMap => engine.MapContext is not null;

    /// <summary>
    /// The tick the served world began at — its age zero. A world's clock is its AGE
    /// (t_24c319ad), so this is the world epoch, 0, and creating a world's content must
    /// not advance it: population is content, not elapsed time. Reported by
    /// <c>POST /api/simulation/start</c> so a caller can see the fresh world started at
    /// tick 0 without racing the simulation loop (t_2f5f2dff).
    /// </summary>
    public long LastWorldStartTick { get; private set; }

    /// <summary>
    /// The living genoses in the served world, or 0 when the world is not running.
    /// This is the number <c>POST /api/simulation/start</c> reports after creating a
    /// world's content (t_2f5f2dff).
    /// </summary>
    public int LivingPopulation =>
        engine.IsRunning ? engine.Economy?.Life.Index.TotalLiving ?? 0 : 0;

    /// <summary>
    /// How many times a world has been created or loaded with a map and no people.
    /// <para>
    /// #179 covered this hazard by refusing to start a population-less world with
    /// <c>409 no_population</c>. The PO ruled that resolution wrong — a world is
    /// created WITH its content (t_2f5f2dff) — so the hazard is now covered by a
    /// warning log and this counter, never by an HTTP status: a world with 0 genoses
    /// looks healthy and is not (t_2b5e32dd), and the server must say so loudly.
    /// Surfaced on <c>GET /api/simulation/status</c> and <c>GET /api/simulation/metrics</c>.
    /// </para>
    /// </summary>
    public long EmptyPopulationWarnings { get; private set; }

    /// <summary>
    /// The last empty-population warning, or null when no world has been created or
    /// loaded without people. Non-null means the served world has a map and no
    /// genoses and the server has said so (see <see cref="EmptyPopulationWarnings"/>).
    /// </summary>
    public string? LastEmptyPopulationWarning { get; private set; }

    /// <summary>
    /// Logs loudly (and counts) a world that has a map and no people. Never refuses
    /// anything: the world is served as-is, the signal is the log line and the
    /// counter (t_2f5f2dff, keeping the real hazard #179 identified).
    /// </summary>
    private void WarnIfNoPopulation(string context)
    {
        if (LivingPopulation > 0)
            return;

        EmptyPopulationWarnings++;
        LastEmptyPopulationWarning =
            $"{context}: the world has a map and no living genoses — 0 genoses is " +
            "indistinguishable from a broken load serving defaults (t_2b5e32dd).";

        logger?.LogWarning(
            "EMPTY WORLD ({Context}): a world with a map and NO POPULATION is being served — " +
            "0 genoses looks healthy and is not (t_2b5e32dd). It is served as-is, not refused " +
            "(t_2f5f2dff); EmptyPopulationWarnings={Count}. Remedy: POST /api/map/create " +
            "{{ population > 0 }} or POST /api/population/generate {{ totalGenoses > 0 }}.",
            context,
            EmptyPopulationWarnings);
    }

    public DateTime? LastSaveTime { get; private set; }
    public DateTime? LastLoadTime { get; private set; }

    /// <summary>
    /// The last periodic persistence failure, if the world is currently failing to
    /// save (e.g. the disk is full). A non-null value means the on-disk world is
    /// behind the live world and the failure is being surfaced, not swallowed:
    /// silently continuing is how a failed write is mistaken for a successful one
    /// (t_9ee2f1ba). It is exposed on <c>GET /api/simulation/status</c> and cleared
    /// on the next successful save.
    /// </summary>
    public string? LastPersistenceError { get; private set; }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await store.InitializeAsync(cancellationToken);
        if (mapPlaneStore is not null)
            await mapPlaneStore.InitializeAsync(cancellationToken);

        try
        {
            var latest = store.LoadLatest();
            if (latest != null)
            {
                logger?.LogInformation("Restoring simulation from snapshot at tick {Tick}", latest.Tick);
                // The boot order of docs/plans/event-sourced-world-state.md §3.2, in one place: the plane
                // is decoded first (P1), the entity documents are read next (P1b), and the engine then
                // builds the world and rebuilds the derived indices from the state it was handed.
                var plane = ResolveMapPlane(latest);
                var loaded = await LoadEntitiesAsync(latest, cancellationToken);
                engine.Restore(loaded.State, loaded.Entities, networkIds, plane);
                LastLoadTime = DateTime.UtcNow;
                // A world is created WITH its content (t_2f5f2dff), so boot does not
                // invent people into a world that was saved without any: populating is
                // the explicit act of starting or creating a world, and auto-populating
                // here would silently resurrect a world that legitimately went extinct.
                // What boot must not do is stay quiet about it — a loaded world with a
                // map and no people is the hazard #179 identified (t_2b5e32dd), so it is
                // served loudly (warning log + counter), never silently and never refused.
                WarnIfNoPopulation("boot");
                StartPeriodicSave();
            }
            else
            {
                logger?.LogInformation("No snapshot found; simulation will start fresh when requested");
            }
        }
        catch (SnapshotSchemaVersionException)
        {
            // A save at another schema is refused, not converted and not quietly abandoned: boot
            // fails with both versions named and the operator's action stated (P0). Starting a fresh
            // world here would look exactly like a successful start over a world that is gone.
            throw;
        }
        catch (MapPlaneRefusedException)
        {
            // Same rule for the plane (P1): a save whose plane is missing, corrupt or from another
            // world is refused, never filled in by generating one. Booting "fresh" here would look
            // exactly like a successful start over a world whose terrain is gone.
            throw;
        }
        catch (WorldLoadCoverageException)
        {
            // And the same rule for coverage (P1b, §3.4): a load that cannot produce a component names
            // it and refuses to start. Starting anyway would serve a world whose entities quietly hold
            // defaults — the failure a manual acceptance pass cannot see.
            throw;
        }
        catch (Exception ex)
        {
            // Resets the SIMULATION, not the store: the loaded world could not be restored, so nothing is
            // served — but no document, event, snapshot or table is touched here. A failed load only ever
            // refuses; the world-store reset is a separate explicit operator action (§5.1).
            logger?.LogError(ex, "Failed to restore from snapshot; resetting simulation and starting fresh");
            engine.Shutdown();
        }
    }

    /// <summary>
    /// The entity half of the load path (P1b, <c>docs/plans/event-sourced-world-state.md</c> §3.2): the
    /// snapshot supplies the world's non-entity state and the plane pointer, and the loader reads the
    /// projection's entity documents and enforces the coverage contract. With no loader wired (a test, or a
    /// host with no document store) no entity row is produced at all — since P2 the snapshot carries no entity
    /// collection to stand in for them.
    /// </summary>
    private async Task<WorldLoadResult> LoadEntitiesAsync(
        PersistedWorldState snapshot,
        CancellationToken cancellationToken)
    {
        if (worldLoader is null)
        {
            logger?.LogWarning(
                "World load: no entity loader is wired, so no entity document is read and no coverage guard " +
                "runs (P1b). The snapshot no longer carries entity collections (P2), so this world has no " +
                "entities.");
            return WorldLoadResult.Unchanged(snapshot);
        }

        var loaded = await worldLoader.LoadAsync(snapshot, cancellationToken);
        foreach (var note in loaded.Notes)
            logger?.LogInformation("World load: {Note}", note);

        return loaded;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        StopPeriodicSave();

        if (engine.IsRunning)
        {
            try
            {
                SaveSnapshot();
                logger?.LogInformation("Final snapshot saved before shutdown");
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Failed to save final snapshot during shutdown");
            }
            engine.Shutdown();
            networkIds.Clear();
        }
        
        await Task.CompletedTask;
    }

    /// <summary>
    /// Starts the simulation, creating the world's content — a world is its map AND
    /// its people, not a map alone (PO ruling, t_2f5f2dff). The map is built first and
    /// the population is created on it; the count comes from the same resolution
    /// <c>POST /api/map/create</c> uses (<see cref="WorldPopulation.Resolve"/>), which
    /// is the world's default when the caller names none.
    /// <para>
    /// Generation runs at the world's start tick, so a fresh populated world still
    /// starts at tick 0 — population is content, not elapsed time (t_24c319ad).
    /// </para>
    /// </summary>
    public void StartSimulation(int? population = null)
    {
        lifecycleGate.Wait();
        try
        {
            if (engine.IsRunning)
                return;

            networkIds.Clear();
            // A world's clock is its AGE, so a new world begins at the world epoch —
            // never the replaced world's tick (t_24c319ad). The age zero is recorded
            // explicitly rather than re-read from the live clock: the simulation loop is
            // ticking while the content is created, so a re-read would report a tick
            // that has already moved on.
            engine.Initialize(startTick: SimulationEngine.WorldEpoch);
            LastWorldStartTick = SimulationEngine.WorldEpoch;

            var genoses = WorldPopulation.Resolve(population);
            if (genoses > 0)
            {
                logger?.LogInformation(
                    "Creating the world's content: {Genoses} genoses on map {MapId} ({Width}x{Height}, seed {Seed})",
                    genoses,
                    engine.MapOptions.MapId,
                    engine.MapOptions.Width,
                    engine.MapOptions.Height,
                    engine.MapOptions.Seed);

                try
                {
                    engine.GeneratePopulation(genoses, WorldPopulation.DefaultSeed);
                }
                catch (Exception ex)
                {
                    // A world that cannot be populated is not left standing as a map
                    // with nobody in it: tear it down and fail loudly (t_2f5f2dff).
                    logger?.LogError(
                        ex,
                        "World creation failed while generating {Genoses} genoses; the world was not started",
                        genoses);
                    engine.Shutdown();
                    networkIds.Clear();
                    throw new InvalidOperationException(
                        $"The world could not be populated: {ex.Message}", ex);
                }
            }

            WarnIfNoPopulation("start");
            // P1: the world's plane is stored once, here, before any capture can reference it. The world
            // created now is the world its stored plane describes.
            StoreMapPlane();
            StartPeriodicSave();
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public void StopSimulation()
    {
        lifecycleGate.Wait();
        try
        {
            if (!engine.IsRunning)
                return;

            StopPeriodicSave();
            engine.Shutdown();
            networkIds.Clear();
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public PersistedWorldState SaveSnapshot()
    {
        if (!engine.IsRunning)
            throw new InvalidOperationException("Simulation is not running");

        // P1: a capture only POINTS at the stored plane, so the plane has to exist before the snapshot
        // does. Creation writes it; this is the belt to that brace — a world that somehow reaches a
        // capture without a stored plane stores it now, once, instead of writing a snapshot that cannot
        // boot.
        if (engine.MapContext is not null && engine.CurrentMapPlane is null)
            StoreMapPlane();

        var captureStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var state = engine.CaptureState(networkIds);
        var captureMs = System.Diagnostics.Stopwatch.GetElapsedTime(captureStart).TotalMilliseconds;
        store.Save(state);
        LastSaveTime = DateTime.UtcNow;
        // The capture runs under the world lock the tick needs, so its duration is the
        // freeze a client would see. Logged at Debug: it is the number to look at when the
        // in-game clock stalls on a save.
        logger?.LogDebug(
            "Snapshot saved at tick {Tick}: non-entity state only, no entity collection (P2); capture={CaptureMs:F1}ms",
            state.Tick, captureMs);
        return state;
    }

    public void RestoreSnapshot()
    {
        lifecycleGate.Wait();
        try
        {
            if (engine.IsRunning)
                throw new InvalidOperationException("Simulation is running. Stop it before restoring.");

            var latest = store.LoadLatest();
            if (latest == null)
                throw new InvalidOperationException("No snapshot found to restore");

            networkIds.Clear();
            var plane = ResolveMapPlane(latest);
            var loaded = LoadEntitiesAsync(latest, CancellationToken.None).GetAwaiter().GetResult();
            engine.Restore(loaded.State, loaded.Entities, networkIds, plane);
            LastLoadTime = DateTime.UtcNow;
            // Same rule as boot: a world loaded without people is served loudly rather
            // than refused (t_2f5f2dff); see SimulationManager.StartAsync.
            WarnIfNoPopulation("restore");
            StartPeriodicSave();
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    /// <summary>
    /// Replaces the world with a freshly generated map and population. This is a
    /// destructive lifecycle operation: it stops the current simulation, <b>drops and re-provisions the world
    /// store</b> (<see cref="IWorldStoreReset"/>, §5.1 of the plan), builds the new world outside the tick lock,
    /// persists it and signals clients. A new world is a new store — the old world's documents, events, snapshot
    /// and terrain go with it, because a new world's network ids restart at 1 and a stream key is the network id.
    /// </summary>
    public async Task<CreateMapResult> CreateMap(
        CreateMapRequest request,
        IReadOnlyCollection<string> connectedPlayerIds,
        string issuedBy,
        CancellationToken cancellationToken = default)
    {
        await lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            // Re-check inside the gate: a concurrent create could have replaced
            // the world between the endpoint's check and this point.
            if (engine.MapContext is not null && !request.Confirm)
                throw new WorldResetConfirmationRequiredException();

            // The world's population is decided by the SAME resolution
            // POST /api/simulation/start uses (t_2f5f2dff): an explicit count is honoured
            // as given, an absent one resolves to the world's default. Only the source of
            // the count differs between the two creation paths, so they cannot drift.
            var requestedPopulation = WorldPopulation.Resolve(request.Population);

            var startTimestamp = Stopwatch.GetTimestamp();

            var previousMap = engine.BuildMapStatus();
            var oldMapId = string.IsNullOrWhiteSpace(previousMap.MapId) ? "world" : previousMap.MapId;
            var oldMapVersion = previousMap.Version;
            var oldPlacementIds = engine.MapContext?.Map.Placements.Keys
                .Select(networkId => networkId.Value)
                .ToList() ?? new List<ulong>();

            var playerIds = connectedPlayerIds
                .Concat(engine.Players.All().Select(profile => profile.PlayerId))
                .Where(playerId => !string.IsNullOrWhiteSpace(playerId))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            logger?.LogWarning(
                "Creating a new world (issued by {IssuedBy}): seed {Seed}, {Width}x{Height}, population {Population}, {PlayerCount} known player(s), start tick {StartTick}",
                issuedBy,
                request.Seed,
                request.Width,
                request.Height,
                requestedPopulation,
                playerIds.Count,
                SimulationEngine.WorldEpoch);

            StopPeriodicSave();
            if (engine.IsRunning)
                engine.Shutdown();
            networkIds.Clear();
            engine.ClearTransientState();

            // THE RESET (docs/plans/event-sourced-world-state.md §5.1). A new world restarts its entity network
            // ids at 1 while a stream key is the network id alone, so the replaced world's documents, events,
            // snapshot and terrain are dropped and re-provisioned here — otherwise the new world would append
            // onto the old world's streams and the next boot would load two worlds in one save. It happens
            // after the simulation is stopped (nothing of the old world is still being emitted) and before the
            // new one is built (nothing of the new world is written into a store that is about to disappear),
            // and it runs to completion even if the caller disconnects: a half-dropped store is worse than
            // either end state.
            //
            // This is an explicit operator action (the confirmed admin "create world"), NEVER a side effect of
            // anything else. A load that fails — a missing component, a refused plane, another snapshot schema —
            // still only REFUSES, and nothing here is reachable from a load path.
            if (worldStoreReset is not null)
            {
                // The old world's facts that are still queued for the writer are discarded here, before the
                // drop: they belong to the world that is about to be deleted, and the writer cannot tell them
                // from the new world's once they leave the channel. The reset's generation bump covers the one
                // batch the writer may already have dequeued.
                var discarded = engine.DiscardQueuedEvents();
                if (discarded > 0)
                {
                    logger?.LogInformation(
                        "Discarded {DiscardedEvents} queued event(s) of the replaced world before the store reset",
                        discarded);
                }

                logger?.LogWarning(
                    "Resetting the world store for a new world (issued by {IssuedBy}): every document, every event "
                    + "and every table of the store is dropped and re-provisioned before the new world is built",
                    issuedBy);

                await worldStoreReset.ResetAsync(CancellationToken.None);
            }

            engine.MapOptions = new MapOptions
            {
                MapId = "world",
                Version = Math.Max(1, previousMap.Version + 1),
                Seed = request.Seed,
                Width = request.Width,
                Height = request.Height,
                TileSize = 1f
            };
            engine.RandomSeed = request.PopulationSeed;
            // A fresh world's clock starts at the world epoch, NOT the previous
            // world's tick. The world clock is the world's AGE; carrying the old tick
            // forward made a brand-new world inherit the server's calendar position
            // (t_24c319ad). Monotonicity is not required: the event store appends to
            // per-event streams ordered by Marten's own sequence, and the snapshot
            // journal is scoped to the current world by store.Clear() below.
            engine.Initialize(startTick: SimulationEngine.WorldEpoch);
            LastWorldStartTick = SimulationEngine.WorldEpoch;
            StartPeriodicSave();

            PopulationGenerationResult? population = null;
            if (requestedPopulation > 0)
            {
                try
                {
                    population = engine.GeneratePopulation(
                        requestedPopulation,
                        request.PopulationSeed,
                        request.Adults,
                        request.Children);
                }
                catch (Exception ex)
                {
                    StopPeriodicSave();
                    engine.Shutdown();
                    networkIds.Clear();
                    logger?.LogError(
                        ex,
                        "World creation failed while generating a population for {Population} genoses (issued by {IssuedBy})",
                        requestedPopulation,
                        issuedBy);
                    throw new InvalidOperationException(
                        $"The new map could not be populated: {ex.Message} Try a different seed or a larger map.",
                        ex);
                }
            }

            var playerGenosIds = new Dictionary<string, ulong>(StringComparer.Ordinal);
            foreach (var playerId in playerIds)
            {
                var genosNetworkId = engine.EnsurePlayerGenos(playerId);
                engine.EnsurePlayerSpawn(playerId);
                if (genosNetworkId != 0)
                    playerGenosIds[playerId] = genosNetworkId;
            }

            // A world created without people is the hazard #179 identified: it is served
            // (an explicit population of 0 is a legitimate admin request), but loudly
            // (t_2f5f2dff) — never silently, and never as an HTTP refusal.
            WarnIfNoPopulation("create");

            // With the reset above, the replaced world's buildings leave with the store: their BuildingDocuments
            // are dropped and the new world mints its own network ids, so emitting their removal would write the
            // old world's ids and map version into the new world's history. Without a reset service (a test, or a
            // host with no document store) the removals are still the only thing that clears the projection, so
            // they stay on that path.
            if (worldStoreReset is null)
            {
                foreach (var networkId in oldPlacementIds)
                    engine.Emit(new BuildingRemoved(oldMapId, oldMapVersion, networkId, engine.CurrentTick));
            }

            // Drop the replaced world's snapshots before persisting the new one. The
            // store resolves LoadLatest() by the HIGHEST tick, and the fresh world's
            // clock restarts at the world epoch (0), so a surviving snapshot from the
            // replaced world (tick in the hundreds of thousands) would win the next
            // restore and resurrect it. Scoping the journal to the new world keeps
            // "highest tick wins" correct within a world without carrying the clock.
            // With the reset above this deletes from an empty, freshly provisioned table; it is kept for a host
            // without a reset service (a test, or no Postgres), and it is the last word on the journal either
            // way — any stale capture an in-flight old-world save could still file here is dropped before the
            // new world's own snapshot is written.
            store.Clear();
            // P1: the new world's plane is stored (one row per world identity) BEFORE the snapshot that
            // points at it — a snapshot whose plane is not stored is refused at boot, so the order is the
            // write side's half of the guarantee.
            StoreMapPlane();
            SaveSnapshot();
            await SaveWorldDocumentsAsync();

            var mapStatus = engine.BuildMapStatus();
            var result = new CreateMapResult(
                mapStatus.MapId,
                mapStatus.Version,
                mapStatus.LayoutVersion,
                mapStatus.Seed,
                mapStatus.Width,
                mapStatus.Height,
                mapStatus.Buildings,
                population?.Total ?? 0,
                playerGenosIds.Count,
                (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                // The world's age zero, recorded when it was created — not a re-read of
                // the live clock, which the running loop has already advanced (t_24c319ad).
                LastWorldStartTick);

            worldResetNotifier?.NotifyWorldReset(new WorldResetMessage
            {
                MapId = result.MapId,
                MapVersion = result.Version,
                LayoutVersion = result.LayoutVersion,
                Seed = result.Seed,
                Tick = engine.CurrentTick
            });

            logger?.LogWarning(
                "World reset complete (issued by {IssuedBy}): seed {Seed}, {Buildings} buildings, {Population} population, {Players} player(s) in {ElapsedMs} ms",
                issuedBy,
                result.Seed,
                result.Buildings,
                result.Population,
                result.Players,
                result.ElapsedMs);

            return result;
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public ulong AddGenos(string name, int age)
    {
        var result = ExecuteAdminSync(
            new Genelife.Api.Commands.CreateGenosCommand(Guid.NewGuid(), "system", name, age));

        if (!result.Accepted || result.Payload is not ulong networkId)
            throw new InvalidOperationException(result.Error ?? "Failed to add genos.");

        return networkId;
    }

    /// <summary>
    /// Every living genos, answered from the world: the engine's published snapshot when there is
    /// one, otherwise a query of the ECS world. Persistence is not in the chain — a request never
    /// reads Postgres (P0b) — and with no world loaded the answer is empty rather than the last
    /// saved documents.
    ///
    /// <para>
    /// The <see cref="Task{TResult}"/> shape is kept because the routes await it; nothing here is
    /// I/O, so it completes synchronously.
    /// </para>
    /// </summary>
    public Task<List<GenosStatus>> GetAllGenosesAsync()
    {
        var snapshot = engine.GetLatestSnapshot();
        if (snapshot != null)
            return Task.FromResult(snapshot.Genoses);

        var genoses = engine.TryExecuteWithWorld(world =>
        {
            var repository = new GenosRepository(world, networkIds, engine.Economy, engine.MapContext);
            return repository.GetAll();
        });

        return Task.FromResult(genoses ?? new List<GenosStatus>());
    }

    /// <summary>
    /// The agents' draw positions for a tile rect (or all agents when the rect is
    /// omitted), stamped with the tick they were read at. Its own resource,
    /// separate from the map protocol — see
    /// <see cref="SimulationEngine.BuildGenosPositions"/>.
    /// </summary>
    public GenosPositionBatch GetGenosPositions(int? minX, int? minY, int? maxX, int? maxY) =>
        engine.BuildGenosPositions(minX, minY, maxX, maxY);

    public ulong AddCompany(string name)
    {
        var result = ExecuteAdminSync(
            new Genelife.Api.Commands.CreateCompanyCommand(Guid.NewGuid(), "system", name));

        if (!result.Accepted || result.Payload is not ulong networkId)
            throw new InvalidOperationException(result.Error ?? "Failed to add company.");

        return networkId;
    }

    /// <summary>
    /// One company, answered from the world (published snapshot, then the ECS world) — never from
    /// Postgres. <c>null</c> when the world does not hold it <b>or</b> when no world is loaded, which
    /// the route already answers as 404: no world is not the last saved world.
    /// </summary>
    public Task<CompanyStatus?> GetCompanyAsync(ulong networkId)
    {
        var snapshot = engine.GetLatestSnapshot();
        if (snapshot != null)
        {
            var company = snapshot.Companies.Find(c => c.NetworkId == networkId);
            if (company != null)
                return Task.FromResult<CompanyStatus?>(company);
        }

        var companyStatus = engine.TryExecuteWithWorld(world =>
        {
            var repository = new CompanyRepository(world, GetIndex(), networkIds, engine.Economy, map: engine.MapContext);
            return repository.Get(new NetworkId(networkId));
        });

        return Task.FromResult(companyStatus);
    }

    public WorldDataStatus GetWorldData()
    {
        return engine.GetWorldData();
    }

    /// <summary>
    /// The town a <b>player</b> draws (GLF-72, PO ruling 2026-12-04): the same world read with every
    /// per-genos money field absent and the operator ledger section empty. Built as a <b>copy</b> of the
    /// shared cached payload and cached once against the source instance — the redacted view is
    /// caller-independent, so every player gets the same object, and the admin's payload is never
    /// mutated by a player's read.
    /// </summary>
    public WorldDataStatus GetPlayerWorldData()
    {
        var source = GetWorldData();
        var cached = Volatile.Read(ref cachedPlayerWorldData);
        if (cached is not null && ReferenceEquals(Volatile.Read(ref cachedPlayerWorldDataSource), source))
            return cached;

        var redacted = source.WithoutPerGenosMoney();
        Volatile.Write(ref cachedPlayerWorldDataSource, source);
        Volatile.Write(ref cachedPlayerWorldData, redacted);
        return redacted;
    }

    private WorldDataStatus? cachedPlayerWorldData;
    private WorldDataStatus? cachedPlayerWorldDataSource;

    /// <summary>
    /// One genos' current in-game day — closed action spans plus the span in flight — for the ribbon's
    /// single timeline. Null when the world is not running or the genos is unknown to it.
    /// </summary>
    public GenosDayStatus? GetGenosDay(ulong networkId) => engine.BuildGenosDay(networkId);

    public MapStatus GetMapStatus() => engine.BuildMapStatus();

    public MapSnapshot GetMapSnapshot() => engine.BuildMapSnapshot();

    public MapManifest GetMapManifest() => engine.BuildMapManifest();

    public MapChunkBatch? GetMapChunks(int cxMin, int cyMin, int cxMax, int cyMax) =>
        engine.BuildMapChunks(cxMin, cyMin, cxMax, cyMax);

    /// <summary>
    /// Per-chunk revisions for one chunk rect: the dense grid when <paramref name="since"/> is
    /// omitted/0, the deltas (or <c>Unchanged</c>) otherwise. See
    /// <see cref="SimulationEngine.BuildMapChunkVersions"/>.
    /// </summary>
    public MapChunkVersions? GetMapChunkVersions(int x0, int y0, int x1, int y1, int? since) =>
        engine.BuildMapChunkVersions(x0, y0, x1, y1, since);

    /// <summary>
    /// Applies one terrain mutation command (<c>POST /api/map/edits</c>, P3): validated first, then
    /// appended tile by tile through the world's <c>ChunkStore</c>, all under the engine's world write
    /// lock. <c>null</c> when no world (or no chunk store) is loaded.
    ///
    /// <para>
    /// <b>And re-stores the world's plane when the ground changed</b> (P1,
    /// <c>docs/plans/event-sourced-world-state.md</c> §5). <b>Why here, and why this is enough:</b> a
    /// terrain edit is the one path by which the ground changes after generation, so it is the one place a
    /// stored plane goes stale. The same commit also bakes chunks — <c>ChunkStore.Write</c> compacts a
    /// chunk once its journal crosses <c>ChunkStore.CompactionThreshold</c>, inside the same world write
    /// lock — so a bake is covered by this write and needs none of its own. A capture does <b>not</b>
    /// rewrite the plane: the plane is the terrain, and 600 ticks of simulation do not move a single tile.
    /// </para>
    /// </summary>
    public TerrainEditResult? ApplyTerrainEdit(TerrainEditCommand command)
    {
        var result = engine.ApplyTerrainEdit(command);
        if (result is { Accepted: true, TilesChanged: > 0 })
            StoreMapPlane();

        return result;
    }

    /// <summary>
    /// Encodes the live plane, writes it as this world identity's row, and only then points captures at it
    /// (P1). A failure here is logged and leaves the previous pointer in place: the stored plane is then
    /// the one from before the change, which the save's chunk store replays the edits onto.
    /// </summary>
    private void StoreMapPlane()
    {
        if (mapPlaneStore is null)
            return;

        try
        {
            var record = engine.CaptureMapPlane();
            if (record is null)
                return;

            // The identity the newest save still points at is handed over so the store's retention prune can
            // never delete it (P4): the pointer moves to this new row only after the write succeeds, and the next
            // capture is what records it, so until then the previous identity is the only plane a boot can
            // resolve. Null on a fresh world, whose snapshot journal was cleared before this write.
            mapPlaneStore.Save(record, engine.CurrentMapPlane?.Identity);
            engine.AttachMapPlane(record.ToReference());

            logger?.LogInformation(
                "Stored the world's tile plane ({Bytes:N0} B, {Width}x{Height}, encoding v{Encoding}, digest {Digest}, identity {Identity})",
                record.Payload.Length,
                record.Width,
                record.Height,
                record.EncodingVersion,
                record.Digest,
                record.Identity.Describe());
        }
        catch (Exception ex)
        {
            // The world keeps running on the plane in memory; the store keeps the plane it already had.
            // What must never happen is a snapshot naming a plane nobody wrote, which is why the pointer
            // moves only after the write succeeds.
            logger?.LogError(ex, "Could not store the world's tile plane; the previously stored plane is kept");
        }
    }

    /// <summary>
    /// Resolves and decodes the plane a save points at, verifying identity, digest and dimensions before a
    /// tile is written (P1). A host without a plane store cannot resolve one, so it passes null and the
    /// engine generates the plane as it did before P1; every host that has the store refuses a save whose
    /// plane does not verify (<see cref="MapPlaneRefusedException"/>), naming the check that failed.
    /// </summary>
    private TileFlags[]? ResolveMapPlane(PersistedWorldState state)
    {
        if (mapPlaneStore is null)
            return null;

        if (string.IsNullOrWhiteSpace(state.Map.CanonicalSignature) || state.Map.Width <= 0 || state.Map.Height <= 0)
            return null; // a save with no world has no plane to resolve

        return MapPlaneCodec.Resolve(state.Map, mapPlaneStore);
    }

    public MapOverview? GetMapOverview() => engine.BuildMapOverview();

    public MapLandUse? GetMapLandUse() => engine.BuildMapLandUse();

    public MapHealthStatus GetMapHealth() => engine.BuildMapHealth();

    public IReadOnlyList<Genelife.Application.Systems.MapMetricsSnapshot> GetMapMetrics() => engine.MapMetricsHistory;

    public MapViewportStatus? GetMapViewport(int minX, int minY, int maxX, int maxY) =>
        engine.BuildMapViewport(minX, minY, maxX, maxY);

    public MapBuildingStatus? GetMapBuilding(ulong networkId) => engine.BuildMapBuilding(networkId);

    public List<MapBuildingStatus> GetMapBuildings(IReadOnlyList<ulong> ids) => engine.BuildMapBuildings(ids);

    /// <summary>
    /// Every company, answered from the world (published snapshot, then the ECS world) — never from
    /// Postgres. With no world loaded the answer is empty, not the last saved documents.
    /// </summary>
    public Task<List<CompanyStatus>> GetAllCompaniesAsync()
    {
        var snapshot = engine.GetLatestSnapshot();
        if (snapshot != null)
            return Task.FromResult(snapshot.Companies);

        var companies = engine.TryExecuteWithWorld(world =>
        {
            var repository = new CompanyRepository(world, GetIndex(), networkIds, engine.Economy, map: engine.MapContext);
            return repository.GetAll();
        });

        return Task.FromResult(companies ?? new List<CompanyStatus>());
    }

    public bool DeleteCompany(ulong networkId)
    {
        return engine.ExecuteWithWorld(world =>
        {
            var repository = new CompanyRepository(world, GetIndex(), networkIds, engine.Economy, map: engine.MapContext);
            return repository.Delete(new NetworkId(networkId));
        });
    }

    public bool DeleteGenos(ulong networkId)
    {
        var result = ExecuteAdminSync(
            new Genelife.Api.Commands.DeleteGenosCommand(Guid.NewGuid(), "system", networkId));

        if (!result.Accepted)
            throw new InvalidOperationException(result.Error ?? "Failed to delete genos.");

        return result.Payload is bool deleted && deleted;
    }

    public void SetGenosAction(ulong networkId, string actionType)
    {
        var result = ExecuteAdminSync(
            new Genelife.Api.Commands.SetGenosActionCommand(Guid.NewGuid(), "system", networkId, actionType));

        if (!result.Accepted)
            throw new InvalidOperationException(result.Error ?? "Failed to set genos action.");
    }

    private Genelife.Api.Commands.CommandResult ExecuteAdminSync(Genelife.Api.Commands.AdminCommand command)
    {
        try
        {
            return engine.ExecuteAdminCommandSync(command);
        }
        catch (TimeoutException ex)
        {
            throw new InvalidOperationException(
                "The simulation loop did not apply the admin command in time.",
                ex);
        }
    }

    private Genelife.Components.Employment.EmploymentIndex GetIndex()
    {
        return engine.EmploymentIndex
            ?? throw new InvalidOperationException("Simulation is not running");
    }

    private void StartPeriodicSave()
    {
        saveCts = new CancellationTokenSource();
        saveTimer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        _ = RunPeriodicSave(saveCts.Token);
    }

    private void StopPeriodicSave()
    {
        saveCts?.Cancel();
        saveCts?.Dispose();
        saveCts = null;
        saveTimer?.Dispose();
        saveTimer = null;
    }

    private async Task RunPeriodicSave(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await saveTimer!.WaitForNextTickAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!engine.IsRunning)
                break;

            try
            {
                await SaveSnapshotIncrementallyAsync(ct);
                LastPersistenceError = null;
            }
            catch (Exception ex)
            {
                // A periodic save failure used to be logged and forgotten. That made a
                // full disk (or any IO fault) invisible: the process kept serving a live
                // world whose on-disk copy was stale or truncated. Record it so the
                // failure is surfaced rather than swallowed (t_9ee2f1ba).
                LastPersistenceError = $"{ex.GetType().Name}: {ex.Message}";
                logger?.LogCritical(
                    ex,
                    "Periodic persistence failed; the saved world is now BEHIND the live world until the " +
                    "next successful save. LastPersistenceError={Error}",
                    LastPersistenceError);
            }
        }
    }

    private async Task SaveSnapshotIncrementallyAsync(CancellationToken ct)
    {
        // The tick thread captures the snapshot a slice per tick, so the world lock is
        // never held for the whole world. This thread only waits for the finished state
        // and does the store writes, off the tick loop.
        var capture = engine.TryRequestWorldSave(networkIds);
        if (capture == null)
        {
            // Never queue: a save that is behind is skipped and recorded, so a slow store
            // cannot pile captures up behind the tick (and so the gap is visible in logs).
            logger?.LogWarning(
                "Periodic save skipped: the previous snapshot is still capturing or being written (skipped so far: {SkippedSnapshots})",
                engine.SkippedSnapshots);
            return;
        }

        WorldSaveSnapshot? snapshot;
        using (ct.Register(engine.AbandonSnapshot))
            snapshot = await capture.ConfigureAwait(false);

        if (snapshot is null)
            return;

        store.Save(snapshot.State);
        LastSaveTime = DateTime.UtcNow;
        // The capture no longer holds the world lock, so its total is not a client-visible
        // freeze; the worst slice is, and that is the number to watch. Logged at
        // Information so a save cycle is visible in the server log without Debug.
        logger?.LogInformation(
            "Snapshot captured incrementally at tick {Tick}: non-entity state only, no entity collection (P2), {Slices} slice(s), {CaptureMs:F1}ms total, worst slice {WorstSliceMs:F1}ms",
            snapshot.State.Tick,
            snapshot.Slices,
            snapshot.CaptureMilliseconds,
            snapshot.WorstSliceMilliseconds);

        if (snapshot.Batch != null && worldPersistence != null)
            await worldPersistence.SaveBatchAsync(snapshot.Batch);
    }

    private async Task SaveWorldDocumentsAsync()
    {
        if (worldPersistence == null)
            return;

        try
        {
            var batch = engine.PrepareSave();
            if (batch != null)
                await worldPersistence.SaveBatchAsync(batch);
        }
        catch (Exception ex)
        {
            // Propagate: the caller surfaces the failure (periodic save records it on
            // LastPersistenceError; CreateMap fails the create). Swallowing it here made
            // a broken write indistinguishable from a successful one (t_9ee2f1ba).
            throw new InvalidOperationException(
                $"World save to the document store failed: {ex.Message}", ex);
        }
    }

    public void Dispose()
    {
        StopPeriodicSave();
        (store as IDisposable)?.Dispose();
        engine.Dispose();
        lifecycleGate.Dispose();
    }
}