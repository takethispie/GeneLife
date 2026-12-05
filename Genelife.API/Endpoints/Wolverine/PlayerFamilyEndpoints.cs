using Genelife.Api.Auth;
using Genelife.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Wolverine.Http;

namespace Genelife.Api.Endpoints.Wolverine;

/// <summary>
/// The player-policy household read (D-V8-2, reversed 2026-12-05): a player reads the household of
/// <b>any</b> genos named in the route — its members' names, roles and each member's cause lines — so the
/// genos sheet can show a household the player does not control with the same detail as their own.
///
/// <para>
/// The rule used to be D-V8-2's "own genos only", refused <c>403 not_owner</c> for anyone else. The owner
/// reversed it: the HUD answered <c>refused - not permitted</c> for a genos the player does not control,
/// and the instruction was to "show all the details as for the genos you control". What is served is the
/// genos the route names, never the caller's — a caller's identity is not consulted at all.
/// </para>
///
/// <para>
/// This is still a player route, deliberately separate from <see cref="FamilyEndpoints"/>: every route
/// there is the admin composition surface and stays <c>AuthPolicies.Admin</c> — nothing here loosens it.
/// A genos that does not exist, or that belongs to no household, is <c>404</c> with a plain message; the
/// read never refuses on ownership, so there is no <c>403</c> left on this path.
/// </para>
/// </summary>
public static class PlayerFamilyEndpoints
{
    [WolverineGet("/api/family/genoses/{genosNetworkId:long}/household")]
    [Authorize(Policy = AuthPolicies.Player)]
    public static IResult HouseholdByGenos(SimulationEngine engine, ulong genosNetworkId) =>
        engine.BuildPlayerHousehold(genosNetworkId) is { } household
            ? Results.Ok(household)
            : Results.NotFound(new { message = "That genos does not belong to a household." });
}
