using Genelife.Api.Auth;
using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Wolverine.Http;

namespace Genelife.Api.Endpoints.Wolverine;

/// <summary>
/// Structured cause facts for the play surface (GDD ch.08 §8.5(2)). The server
/// sends facts only; the client owns the phrasing.
///
/// <para>
/// <c>GET /api/causes/{genosNetworkId}</c> is a player read (D-V8-2 reversed 2026-12-05): it serves the
/// causes of the genos named in the route, whoever controls it, so the sheet can render another genos's
/// STATUS and CAUSES as it does the player's own. It states <c>AuthPolicies.Player</c> on itself rather
/// than inheriting an audience from the file (GLF-53) — the audience of this route changed from operator
/// to player, and the attribute is the record of it.
/// </para>
///
/// <para>
/// <c>GET /api/causes/me</c> is unchanged: the self-scoped convenience that resolves the caller's own
/// genos, not the general read.
/// </para>
/// </summary>
public static class CauseEndpoints
{
    [WolverineGet("/api/causes/{genosNetworkId:long}")]
    [Authorize(Policy = AuthPolicies.Player)]
    public static IResult Get(ulong genosNetworkId, SimulationEngine engine)
    {
        var causes = engine.BuildCauses(genosNetworkId);
        return causes is null
            ? Results.NotFound(new { message = "Genos not found" })
            : Results.Ok(causes);
    }

    [WolverineGet("/api/causes/me")]
    [Authorize(Policy = AuthPolicies.Player)]
    public static IResult Me(SimulationEngine engine, HttpContext http)
    {
        var playerId = http.User.GetPlayerId() ?? string.Empty;
        var genosNetworkId = engine.GetPlayerGenosNetworkId(playerId);
        if (genosNetworkId == 0)
        {
            engine.EnsurePlayerGenos(playerId);
            genosNetworkId = engine.GetPlayerGenosNetworkId(playerId);
        }

        var causes = genosNetworkId == 0 ? null : engine.BuildCauses(genosNetworkId);
        return causes is null
            ? Results.NotFound(new { message = "Cause payload is not available yet" })
            : Results.Ok(causes);
    }
}
