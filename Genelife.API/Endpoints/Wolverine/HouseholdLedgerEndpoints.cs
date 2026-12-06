using Genelife.Api.Auth;
using Genelife.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Wolverine.Http;

namespace Genelife.Api.Endpoints.Wolverine;

/// <summary>
/// The household ledger (item 67): the caller's OWN household, as the M03 household screen reads it.
/// One route, <c>AuthPolicies.Player</c>, session-scoped by construction — it takes no genos id, so a
/// client cannot ask for another life's household, wages, pantry or lineage.
///
/// <para>
/// <b>Why a sibling route and not an extension of <c>/api/family/genoses/{id}/household</c>.</b> That
/// route is the genos sheet's read: it names a genos IN THE PATH and serves the household of <i>any</i>
/// genos to any player (D-V8-2 as reversed 2026-12-05), and its payload is members, roles and cause lines.
/// Widening it would do two things at once — change an existing route's shape, and publish every member's
/// wage, the pooled cash, the pantry and the family record of a household the caller does not live in.
/// A sibling <c>/me</c> read keeps that route exactly as it is and gives this one the same identity rule as
/// <c>/api/payslips/me</c> and <c>/api/causes/me</c>: the life comes from the session, never the request.
/// </para>
///
/// <para>
/// A genos whose household does not exist, or a player with no life yet, is <c>404</c> with a plain
/// message: the screen's own "no household" state, never a plausible empty household.
/// </para>
/// </summary>
public static class HouseholdLedgerEndpoints
{
    [WolverineGet("/api/household/ledger")]
    [Authorize(Policy = AuthPolicies.Player)]
    public static IResult Ledger(SimulationEngine engine, HttpContext http)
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

        return engine.BuildHouseholdLedger(genosNetworkId) is { } ledger
            ? Results.Ok(ledger)
            : Results.NotFound(new { message = "That genos does not belong to a household." });
    }
}
