using Genelife.Api.Auth;
using Genelife.Api.Services;
using Genelife.Economy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Wolverine.Http;

namespace Genelife.Api.Endpoints.Wolverine;

/// <summary>
/// The player's own payslips (GLF-66): the last N pay cycles over <c>WagesPaid</c>, where a player
/// already reads money — beside <c>/api/causes/me</c>.
///
/// <para><b>Player-scoped by construction.</b> The route takes no genos id: the life is resolved from
/// the authenticated session with the same <c>GetPlayerGenosNetworkId</c> every other <c>/me</c> route
/// uses. A genos id in the query string is not read, so a client cannot ask for another life's
/// document — there is no parameter it could put an id in.</para>
/// </summary>
public static class PayslipEndpoints
{
    /// <summary>The most a caller can ask for; the archive keeps this many per life.</summary>
    public const int MaxTake = PayslipArchive.CapacityPerGenos;

    [WolverineGet("/api/payslips/me")]
    [Authorize(Policy = AuthPolicies.Player)]
    public static IResult Me(SimulationEngine engine, HttpContext http, int take = 10)
    {
        var playerId = http.User.GetPlayerId() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(playerId))
            return Results.Unauthorized();

        var genosNetworkId = engine.GetPlayerGenosNetworkId(playerId);
        if (genosNetworkId == 0)
        {
            engine.EnsurePlayerGenos(playerId);
            genosNetworkId = engine.GetPlayerGenosNetworkId(playerId);
        }

        if (genosNetworkId == 0)
            return Results.NotFound(new { message = "Player genos is not available yet" });

        // take is advisory only: the archive is the bound, and a larger ask never reaches another life.
        var payslips = engine.BuildPayslips(genosNetworkId, Math.Clamp(take, 1, MaxTake));
        return payslips is null
            ? Results.NotFound(new { message = "Payslips are not available yet" })
            : Results.Ok(payslips);
    }
}
