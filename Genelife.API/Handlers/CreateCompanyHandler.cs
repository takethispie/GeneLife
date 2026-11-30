using Genelife.Api.Commands;
using Genelife.Api.Services;
using Genelife.Messages.Commands;
using Microsoft.AspNetCore.Http;

namespace Genelife.Api.Handlers;

public static class CreateCompanyHandler
{
    public static IResult Handle(CreateCompany command, SimulationEngine engine)
    {
        if (string.IsNullOrWhiteSpace(command.Name))
            return Results.BadRequest(new { message = "Name is required" });

        var commandId = engine.EnqueueAdminCommand(new CreateCompanyCommand(
            Guid.NewGuid(),
            "system",
            command.Name));
        return Results.Accepted($"/api/commands/{commandId}", new { commandId });
    }
}
