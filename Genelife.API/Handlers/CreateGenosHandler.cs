using Genelife.Api.Commands;
using Genelife.Api.Services;
using Genelife.Messages.Commands;
using Microsoft.AspNetCore.Http;

namespace Genelife.Api.Handlers;

public static class CreateGenosHandler
{
    public static IResult Handle(CreateGenos command, SimulationEngine engine)
    {
        if (string.IsNullOrWhiteSpace(command.Name))
            return Results.BadRequest(new { message = "Name is required" });

        var commandId = engine.EnqueueAdminCommand(new CreateGenosCommand(
            Guid.NewGuid(),
            "system",
            command.Name,
            command.Age));
        return Results.Accepted($"/api/commands/{commandId}", new { commandId });
    }
}
