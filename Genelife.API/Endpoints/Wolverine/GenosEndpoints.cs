using System.Reflection;
using Genelife.Api.Auth;
using Genelife.Api.Commands;
using Genelife.Api.Services;
using Genelife.Api.DTOs;
using Genelife.Api.Models;
using Genelife.Messages.Commands;
using Genelife.Messages.Queries;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Wolverine.Http;

namespace Genelife.Api.Endpoints.Wolverine;

public static class GenosEndpoints
{
    [WolverinePost("/api/genoses")]
    public static IResult CreateGenos(CreateGenos command, SimulationEngine engine, HttpContext http)
    {
        if (string.IsNullOrWhiteSpace(command.Name))
            return Results.BadRequest(new { message = "Name is required" });

        return Enqueue(engine, new CreateGenosCommand(
            Guid.NewGuid(),
            http.User.Identity?.Name ?? "admin",
            command.Name,
            command.Age));
    }

    [WolverineGet("/api/genoses")]
    public static Task<List<GenosStatus>> GetAllGenoses(GetAllGenoses _, SimulationManager simulationManager)
    {
        return simulationManager.GetAllGenosesAsync();
    }

    /// <summary>
    /// The agents' DRAW positions — its own resource, separate from the map
    /// protocol. The map is static and cacheable; agents move every tick, so this
    /// is a small, frequently-polled read that carries only
    /// <c>{ networkId, x, y }</c> plus the tick it was read at.
    ///
    /// <para>
    /// The <c>minX/minY/maxX/maxY</c> rectangle is an optional filter in world
    /// TILE coordinates; a client passes the rect it is drawing and gets the
    /// agents whose tile falls inside it (inclusive). All four bounds must be
    /// supplied together, or none: with none, every agent is returned (about
    /// 5000 rows — a few hundred KB — so a renderer should always pass a rect).
    /// An inverted or partial rectangle is a defined 400.
    /// </para>
    ///
    /// <para>
    /// The response is stamped with <c>asOfTick</c> so the client can tell a
    /// current payload from a stale one and render the difference rather than a
    /// plausible zero (V8 AC-4b).
    /// </para>
    /// </summary>
    [WolverineGet("/api/genoses/positions")]
    public static IResult GetGenosPositions(
        int? minX,
        int? minY,
        int? maxX,
        int? maxY,
        SimulationManager simulationManager)
    {
        var supplied = (minX.HasValue ? 1 : 0) + (minY.HasValue ? 1 : 0)
                     + (maxX.HasValue ? 1 : 0) + (maxY.HasValue ? 1 : 0);

        if (supplied is not (0 or 4))
        {
            return Results.BadRequest(new
            {
                code = "incomplete-rect",
                message = "Supply minX, minY, maxX and maxY together, or omit all four to read every agent."
            });
        }

        if (supplied == 4 && (minX > maxX || minY > maxY))
        {
            return Results.BadRequest(new
            {
                code = "invalid-rect",
                message = "The genos position rectangle is inverted (min must not exceed max)."
            });
        }

        return Results.Ok(simulationManager.GetGenosPositions(minX, minY, maxX, maxY));
    }

    [WolverineGet("/api/genoses/{networkId}")]
    public static async Task<IResult> GetGenos(ulong networkId, SimulationManager simulationManager)
    {
        var genoses = await simulationManager.GetAllGenosesAsync();
        var genos = genoses.FirstOrDefault(s => s.NetworkId == networkId);
        if (genos == null)
            return Results.NotFound(new { message = "Genos not found" });

        return Results.Ok(genos);
    }

    /// <summary>
    /// One genos' current in-game day: what he did today and what he is doing now. This is the whole
    /// data source for the ribbon's single timeline — <c>entries</c> are CLOSED spans sorted by start
    /// tick, <c>current</c> is the span in flight, and every value is a TICK: the client converts with
    /// <c>ticksPerDay</c> and draws nothing outside the day.
    ///
    /// <para>
    /// An empty day is <c>entries: []</c> and <c>current: null</c>; no span is ever invented to fill the
    /// strip. <c>asOfTick</c> is the freshness stamp, so a client can tell a current payload from a
    /// stale one instead of rendering a plausible zero.
    /// </para>
    ///
    /// <para>
    /// The path is singular (<c>/api/genos</c>) because it is the per-genos resource, not the
    /// <c>/api/genoses</c> admin collection.
    /// </para>
    /// </summary>
    [WolverineGet("/api/genos/{networkId}/day")]
    public static IResult GetGenosDay(ulong networkId, SimulationManager simulationManager)
    {
        var day = simulationManager.GetGenosDay(networkId);
        if (day is null)
            return Results.NotFound(new { message = "Genos not found" });

        return Results.Ok(day);
    }

    /// <summary>
    /// An operator places one genos on a tile (GLF-88). <b>Admin-only</b>: the player dialect has no
    /// teleport — a player walks (<c>WalkToBuilding</c>, GLF-85) — and this exists so a state that a
    /// player cannot reach on demand (a life far from every open office, hence
    /// <c>SeatSearch.outcome = none_near</c>) is producible reproducibly instead of by editing a save.
    ///
    /// <para>The answer is <b>the tile the genos actually stands on</b>, read back from the world, and a
    /// tile that cannot be stood on is <b>refused with the existing vocabulary</b> rather than clamped:
    /// <c>out_of_range</c> outside the world, <c>invalid_state</c> for water/a wall or a dead genos,
    /// <c>world_not_ready</c> before a world exists, <c>genos_not_found</c> for an unknown id.</para>
    /// </summary>
    [WolverinePost("/api/genoses/{networkId}/position")]
    [Authorize(Policy = AuthPolicies.Admin)]
    public static IResult PlaceGenos(
        ulong networkId,
        AdminPlaceGenosRequest request,
        SimulationEngine engine)
    {
        var result = engine.AdminPlaceGenos(networkId, new Genelife.Map.TileCoord(request.TileX, request.TileY));
        return result.Outcome switch
        {
            AdminPlaceGenosOutcome.Moved => Results.Ok(result.Position),
            AdminPlaceGenosOutcome.GenosNotFound => Results.NotFound(new
            {
                code = "genos_not_found", message = "That genos does not exist in this world."
            }),
            AdminPlaceGenosOutcome.WorldNotReady => Results.Conflict(new
            {
                code = "world_not_ready", message = "The world is not ready yet."
            }),
            AdminPlaceGenosOutcome.Dead => Results.Conflict(new
            {
                code = "invalid_state", message = "That genos is dead and cannot be placed."
            }),
            AdminPlaceGenosOutcome.OutsideWorld => Results.BadRequest(new
            {
                code = "out_of_range", message = "That tile is outside the world."
            }),
            _ => Results.BadRequest(new
            {
                code = "invalid_state", message = "A genos cannot stand on that tile."
            })
        };
    }

    [WolverinePost("/api/genoses/{networkId}/action")]
    public static IResult SetGenosAction(
        ulong networkId,
        SetGenosAction command,
        SimulationEngine engine,
        HttpContext http)
    {
        return Enqueue(engine, new SetGenosActionCommand(
            Guid.NewGuid(),
            http.User.Identity?.Name ?? "admin",
            networkId,
            command.ActionType));
    }

    [WolverineDelete("/api/genoses/{networkId}")]
    public static IResult DeleteGenos(ulong networkId, SimulationEngine engine, HttpContext http)
    {
        return Enqueue(engine, new DeleteGenosCommand(
            Guid.NewGuid(),
            http.User.Identity?.Name ?? "admin",
            networkId));
    }

    private static IResult Enqueue(SimulationEngine engine, AdminCommand command)
    {
        var commandId = engine.EnqueueAdminCommand(command);
        return Results.Accepted($"/api/commands/{commandId}", new { commandId });
    }
}
