using Genelife.Api.Commands;
using Genelife.Api.Services;
using Genelife.Messages.Commands;
using Microsoft.AspNetCore.Http;

namespace Genelife.Api.Handlers;

public static class SetGenosActionHandler
{
    public static IResult Handle(SetGenosAction command, SimulationEngine engine)
    {
        var commandId = engine.EnqueueAdminCommand(new SetGenosActionCommand(
            Guid.NewGuid(),
            "system",
            command.NetworkId,
            command.ActionType));
        return Results.Accepted($"/api/commands/{commandId}", new { commandId });
    }
}
