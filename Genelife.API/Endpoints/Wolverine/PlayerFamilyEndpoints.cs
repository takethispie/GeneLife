using Genelife.Api.Auth;
using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Genelife.Family;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Wolverine.Http;

namespace Genelife.Api.Endpoints.Wolverine;

/// <summary>
/// The player-policy family reads (D-V8-2, GLF-14): a player reads their <b>own</b> genos' household,
/// including the members' names and each member's cause lines, so the genos sheet can show household
/// composition and cause lines without the client deriving either.
///
/// <para>
/// This is a NEW path, deliberately separate from <see cref="FamilyEndpoints"/>: every route there is
/// the admin composition surface and stays <c>AuthPolicies.Admin</c> — nothing here loosens it, and no
/// existing player endpoint is widened to reach a household. The one rule this file enforces is the one
/// D-V8-2 names: the caller's own genos, never another household's. A genos id that is not the caller's
/// is <c>403 not_owner</c> — a refusal the edge can show, not a silent 404.
/// </para>
/// </summary>
public static class PlayerFamilyEndpoints
{
    [WolverineGet("/api/family/genoses/{genosNetworkId:long}/household")]
    [Authorize(Policy = AuthPolicies.Player)]
    public static IResult HouseholdByGenos(SimulationEngine engine, HttpContext http, ulong genosNetworkId)
    {
        var playerId = http.User.GetPlayerId() ?? string.Empty;

        var own = engine.GetPlayerGenosNetworkId(playerId);
        if (own == 0)
        {
            engine.EnsurePlayerGenos(playerId);
            own = engine.GetPlayerGenosNetworkId(playerId);
        }

        // D-V8-2: the decision is PlayerHouseholdPolicy's, not this method's — one rule, pure, and
        // unit-tested where CI's gate can run it. This edge only maps the outcome.
        return PlayerHouseholdPolicy.Decide(own, genosNetworkId) switch
        {
            PlayerHouseholdAccess.NotOwner => Results.Json(
                new { error = "forbidden", message = "You do not control that genos." },
                statusCode: StatusCodes.Status403Forbidden),
            PlayerHouseholdAccess.NoGenos => Results.NotFound(new { message = "Your genos is not available yet" }),
            _ => engine.BuildPlayerHousehold(own) is { } household
                ? Results.Ok(household)
                : Results.NotFound(new { message = "Your genos does not belong to a household." })
        };
    }
}
