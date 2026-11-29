using Genelife.Api.Commands;
using Genelife.Api.Services;
using Genelife.Messages.Commands;
using Microsoft.AspNetCore.Http;

namespace Genelife.Api.Handlers;

public static class DeleteGenosHandler
{
    public static IResult Handle(DeleteGenos command, SimulationEngine engine)
    {
        var commandId = engine.EnqueueAdminCommand(new DeleteGenosCommand(
            Guid.NewGuid(),
            "system",
            command.NetworkId));
        return Results.Accepted($"/api/commands/{commandId}", new { commandId });
    }
}
