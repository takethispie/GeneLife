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
    /// <para><b>The operator ledger does not ride it for a player (GLF-65).</b> <c>recentLedger</c> is
    /// the same buffer <c>GET /api/economy/ledger</c> serves — every entity's money movements — so it
    /// is an operator fact. The field stays on the payload (the admin page reads it there and its
    /// contract does not move) but it is EMPTY unless the caller is an admin, which is decided from the
    /// session's role, never from anything the caller sends.</para>
    /// </summary>
    [WolverineGet("/api/data")]
    [Authorize(Policy = AuthPolicies.Player)]
    public static WorldDataStatus GetWorldData(SimulationManager simulationManager, HttpContext http)
    {
        var data = simulationManager.GetWorldData();
        return http.User.IsInRole(AuthRoles.Admin) ? data : data.WithoutOperatorLedger();
    }
}
