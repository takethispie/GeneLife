using Genelife.Api.Auth;
using Genelife.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Wolverine.Http;

namespace Genelife.Api.Endpoints.Wolverine;

/// <summary>
/// The building interior plan read (GLF-7; track-05 spec §6): one building, the one asked for, player policy.
///
/// <para>
/// A dwelling is served only to the household that rents it — <c>403 not_owner</c> otherwise, never a
/// hall-only or redacted plan (god's ruling 2026-12-04; the same reason as D-V8-2: a partially-served plan
/// is a client special case, and a redacted view confirms the household exists). A non-dwelling is public
/// and needs no claim: a shop or office is not someone's home.
/// </para>
///
/// <para>
/// Read model only, derived from persisted facts. No schema change, no persistence, no prose: the plan
/// carries codes, ids and the <c>specHash</c>; availability comes from
/// <c>POST /api/player/actions/catalogue</c>, never from here.
/// </para>
/// </summary>
public static class PlayerInteriorEndpoints
{
    [WolverineGet("/api/map/buildings/{networkId}/plan")]
    [Authorize(Policy = AuthPolicies.Player)]
    public static IResult Plan(SimulationEngine engine, HttpContext http, ulong networkId)
    {
        var playerId = http.User.GetPlayerId() ?? string.Empty;

        var own = engine.GetPlayerGenosNetworkId(playerId);
        if (own == 0)
        {
            engine.EnsurePlayerGenos(playerId);
            own = engine.GetPlayerGenosNetworkId(playerId);
        }

        var plan = engine.BuildInteriorPlan(networkId, own, out var refusalCode);
        if (plan is not null)
            return Results.Ok(plan);

        // The refusal is the Domain's code, mapped at the edge: not_owner -> not_yours, anything else is
        // "not here" for a building that is not in the world.
        if (string.Equals(refusalCode, PlayerRefusalCodes.NotOwner, StringComparison.Ordinal))
        {
            return Results.Json(
                new { error = "forbidden", message = "You do not control that household." },
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (string.Equals(refusalCode, PlayerRefusalCodes.GenosNotFound, StringComparison.Ordinal))
            return Results.NotFound(new { message = "Your genos is not available yet" });

        return Results.NotFound(new { message = "Building not found" });
    }
}

/// <summary>The wire codes this edge maps; the closed set in <c>PlayerRefusal</c> stays the source.</summary>
internal static class PlayerRefusalCodes
{
    public const string NotOwner = "not_owner";
    public const string GenosNotFound = "genos_not_found";
}
