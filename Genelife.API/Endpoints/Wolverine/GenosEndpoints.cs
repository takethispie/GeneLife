using Genelife.Api.Commands;
using Genelife.Api.Services;
using Genelife.Api.DTOs;
using Genelife.Api.Models;
using Genelife.Messages.Commands;
using Genelife.Messages.Queries;
using Marten;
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

    [WolverineGet("/api/genoses/{networkId}")]
    public static async Task<IResult> GetGenos(ulong networkId, SimulationManager simulationManager)
    {
        var genoses = await simulationManager.GetAllGenosesAsync();
        var genos = genoses.FirstOrDefault(s => s.NetworkId == networkId);
        if (genos == null)
            return Results.NotFound(new { message = "Genos not found" });

        return Results.Ok(genos);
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
