using Genelife.Api.Auth;
using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Wolverine.Http;

namespace Genelife.Api.Endpoints.Wolverine;

public static class WorldDataEndpoints
{
    /// <summary>
    /// The client's world read: the map, the clock and the population, on one payload.
    ///
    /// <para><b>A player's copy carries no money (GLF-72, PO ruling 2026-12-04).</b> The operator's
    /// payload is <see cref="SimulationManager.GetWorldData"/>; a player gets
    /// <see cref="SimulationManager.GetPlayerWorldData"/>, which omits <c>walletBalance</c>,
    /// <c>savingsBalance</c> and the <c>recentLedger</c> section entirely. The role is read from the
    /// session, never from anything the caller sends.</para>
    ///
    /// <para><b>This is the surface, so it is where the redaction is tested.</b> GLF-72 was reopened
    /// because this endpoint still called the older, weaker ledger-only strip
    /// (<c>WithoutOperatorLedger</c>) while the money redaction lived in a helper the route never asked
    /// for: the helper was correct and the wire leaked 720/720 balances. There is now exactly one
    /// redacted view and this endpoint is the only caller of it.</para>
    /// </summary>
    [WolverineGet("/api/data")]
    [Authorize(Policy = AuthPolicies.Player)]
    public static WorldDataStatus GetWorldData(SimulationManager simulationManager, HttpContext http)
    {
        return http.User.IsInRole(AuthRoles.Admin)
            ? simulationManager.GetWorldData()
            : simulationManager.GetPlayerWorldData();
    }
}
