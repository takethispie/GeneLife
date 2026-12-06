using Genelife.Api.Auth;
using Genelife.Api.Commands;
using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Genelife.Api.Snapshots;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Wolverine.Http;

namespace Genelife.Api.Endpoints.Wolverine;

/// <summary>
/// Simulation lifecycle and operational endpoints. These keep the pre-migration
/// routes, status codes and policies while running on the Wolverine HTTP stack.
/// </summary>
public static class SimulationEndpoints
{
    [WolverinePost("/api/simulation/start")]
    [Authorize(Policy = AuthPolicies.Admin)]
    public static IResult Start(SimulationManager simulationManager)
    {
        if (simulationManager.IsRunning)
            return Results.BadRequest(new { message = "Simulation is already running" });

        // A world is its map AND its people: starting creates the world's content
        // rather than standing up a map with nobody in it. #179 refused a
        // population-less world here with 409 { code = "no_population" }; the PO ruled
        // that resolution wrong — "world creation should include creating its content
        // not just the map" (t_2f5f2dff) — so the refusal is gone and the population is
        // created instead. The size is the world's own default, resolved by the same
        // rule POST /api/map/create uses (WorldPopulation.Resolve). The hazard #179
        // identified is still covered, but loudly in the logs and on
        // GET /api/simulation/status, never as an HTTP status.
        try
        {
            simulationManager.StartSimulation();
        }
        catch (InvalidOperationException ex)
        {
            // The map was built but its people could not be: the engine was torn down
            // rather than left serving a map with nobody in it.
            return Results.Problem(
                title: "World creation failed",
                detail: ex.Message,
                statusCode: StatusCodes.Status500InternalServerError);
        }

        return Results.Ok(new
        {
            message = "Simulation started",
            // The content the start just created, so a caller can see the world is
            // populated rather than having to guess from a later read.
            population = simulationManager.LivingPopulation,
            // The world's age zero. A populated fresh world still starts at tick 0:
            // creating people is content, not elapsed time (t_24c319ad).
            tick = simulationManager.LastWorldStartTick
        });
    }

    [WolverinePost("/api/simulation/stop")]
    [Authorize(Policy = AuthPolicies.Admin)]
    public static IResult Stop(SimulationManager simulationManager)
    {
        if (!simulationManager.IsRunning)
            return Results.BadRequest(new { message = "Simulation is not running" });

        simulationManager.StopSimulation();
        return Results.Ok(new { message = "Simulation stopped" });
    }

    [WolverineGet("/api/simulation/status")]
    [Authorize(Policy = AuthPolicies.Player)]
    public static async Task<IResult> Status(SimulationManager simulationManager)
    {
        return Results.Ok(new
        {
            isRunning = simulationManager.IsRunning,
            // Non-null while persistence is failing (e.g. a full disk): the on-disk
            // world is behind the live world. Surfaced so a broken write is visible
            // rather than mistaken for a healthy world (t_9ee2f1ba).
            persistenceError = simulationManager.LastPersistenceError,
            // The loud signal that replaced #179's 409: a world with a map and no
            // people is served, but never silently (t_2f5f2dff). Non-null warning =
            // 0 genoses is real and has been logged; never an HTTP refusal.
            emptyPopulationWarnings = simulationManager.EmptyPopulationWarnings,
            emptyPopulationWarning = simulationManager.LastEmptyPopulationWarning,
            genoses = await simulationManager.GetAllGenosesAsync()
        });
    }

    [WolverineGet("/api/simulation/metrics")]
    [Authorize(Policy = AuthPolicies.Admin)]
    public static IResult Metrics(
        SimulationManager simulationManager,
        SimulationEngine engine,
        SimulationLoop loop,
        ReplicationMetrics replicationMetrics)
    {
        var metrics = engine.GetMetricsSnapshot();
        var replication = replicationMetrics.Snapshot();

        return Results.Ok(new
        {
            isRunning = simulationManager.IsRunning,
            tick = engine.CurrentTick,
            // The empty-population metric: how many times a world has been created or
            // loaded with a map and no people (t_2f5f2dff). This counter is what #179's
            // 409 became — something to alert on, rather than a refusal to serve.
            emptyPopulationWarnings = simulationManager.EmptyPopulationWarnings,
            loop = new
            {
                ticks = loop.TickCount,
                overruns = loop.OverrunCount,
                droppedTicks = loop.DroppedTicks,
                lastTickMs = loop.LastTickMilliseconds,
                tickBudgetMs = loop.TickBudgetMilliseconds,
                targetRatePerSecond = loop.CurrentTickRatePerSecond(),
                effectiveRatePerSecond = loop.EffectiveTickRatePerSecond()
            },
            metrics,
            replication,
            scaling = ScalingTriggers.Evaluate(metrics, replication)
        });
    }

    [WolverinePost("/api/simulation/genoses")]
    [Authorize(Policy = AuthPolicies.Admin)]
    public static IResult AddGenos(AddGenosRequest request, SimulationEngine engine, HttpContext http)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return Results.BadRequest(new { message = "Name is required" });

        var commandId = engine.EnqueueAdminCommand(new CreateGenosCommand(
            Guid.NewGuid(),
            http.User.Identity?.Name ?? "admin",
            request.Name,
            request.Age));
        return Results.Accepted($"/api/commands/{commandId}", new { commandId });
    }

    [WolverineGet("/api/simulation/genoses")]
    [Authorize(Policy = AuthPolicies.Player)]
    public static Task<List<GenosStatus>> GetAllGenoses(SimulationManager simulationManager) =>
        simulationManager.GetAllGenosesAsync();

    [WolverinePost("/api/simulation/save")]
    [Authorize(Policy = AuthPolicies.Admin)]
    public static IResult Save(SimulationManager simulationManager)
    {
        if (!simulationManager.IsRunning)
            return Results.BadRequest(new { message = "Simulation is not running" });

        try
        {
            var state = simulationManager.SaveSnapshot();
            // P2: the payload no longer carries entity collections, so these two counts describe the served
            // world, not the save. The response keeps its shape for the client; what it reports is the world
            // the save belongs to.
            var world = simulationManager.GetWorldData();
            return Results.Ok(new SnapshotInfo
            {
                Tick = state.Tick,
                SchemaVersion = state.SchemaVersion,
                GenosCount = world.Genoses.Count,
                CompanyCount = world.Companies.Count,
                SavedAt = DateTime.UtcNow.ToString("O")
            });
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { message = ex.Message });
        }
    }

    [WolverinePost("/api/simulation/restore")]
    [Authorize(Policy = AuthPolicies.Admin)]
    public static IResult Restore(SimulationManager simulationManager)
    {
        try
        {
            simulationManager.RestoreSnapshot();
            return Results.Ok(new { message = "Simulation restored from latest snapshot" });
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { message = ex.Message });
        }
    }
}
