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

        // StartSimulation() -> engine.Initialize() builds the MAP only, never a
        // population. Starting an empty world therefore used to leave isRunning=true
        // with zero genoses — a state indistinguishable from a broken load serving
        // defaults. Refuse loudly and name the remedy instead of standing up a world
        // with nobody in it (t_7a75bd2a, decided on t_2b5e32dd). The guard runs
        // BEFORE StartSimulation, so the engine is never left marked running.
        if (!simulationManager.HasLivingPopulation())
            return Results.Conflict(new
            {
                code = "no_population",
                message = "The world has no population to simulate. Create a populated world " +
                          "with POST /api/map/create { population > 0 }, or add people with " +
                          "POST /api/population/generate { totalGenoses > 0 }."
            });

        simulationManager.StartSimulation();
        return Results.Ok(new { message = "Simulation started" });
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
            return Results.Ok(new SnapshotInfo
            {
                Tick = state.Tick,
                SchemaVersion = state.SchemaVersion,
                GenosCount = state.Genoses.Count,
                CompanyCount = state.Companies.Count,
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
