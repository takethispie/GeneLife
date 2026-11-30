using Genelife.Api.Commands;
using Genelife.Api.Services;
using Genelife.Api.DTOs;
using Genelife.Messages.Commands;
using Genelife.Messages.Queries;
using Microsoft.AspNetCore.Http;
using Wolverine.Http;

namespace Genelife.Api.Endpoints.Wolverine;

public static class CompanyEndpoints
{
    [WolverinePost("/api/companies")]
    public static IResult CreateCompany(CreateCompany command, SimulationEngine engine, HttpContext http)
    {
        if (string.IsNullOrWhiteSpace(command.Name))
            return Results.BadRequest(new { message = "Name is required" });

        return Enqueue(engine, new CreateCompanyCommand(
            Guid.NewGuid(),
            http.User.Identity?.Name ?? "admin",
            command.Name));
    }

    [WolverineGet("/api/companies")]
    public static Task<List<CompanyStatus>> GetAllCompanies(GetAllCompanies _, SimulationManager simulationManager)
    {
        return simulationManager.GetAllCompaniesAsync();
    }

    [WolverineGet("/api/companies/{networkId}")]
    public static async Task<IResult> GetCompany(ulong networkId, SimulationManager simulationManager)
    {
        var company = await simulationManager.GetCompanyAsync(networkId);
        if (company == null)
            return Results.NotFound(new { message = "Company not found" });

        return Results.Ok(company);
    }

    [WolverineDelete("/api/companies/{networkId}")]
    public static IResult DeleteCompany(ulong networkId, SimulationManager simulationManager)
    {
        try
        {
            var deleted = simulationManager.DeleteCompany(networkId);
            if (!deleted)
                return Results.NotFound(new { message = "Company not found" });

            return Results.Accepted();
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { message = ex.Message });
        }
    }

    private static IResult Enqueue(SimulationEngine engine, AdminCommand command)
    {
        var commandId = engine.EnqueueAdminCommand(command);
        return Results.Accepted($"/api/commands/{commandId}", new { commandId });
    }
}
