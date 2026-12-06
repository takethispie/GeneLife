using System.Reflection;
using Genelife.Api.Auth;
using Genelife.Api.Endpoints.Wolverine;
using Microsoft.AspNetCore.Authorization;

namespace Genelife.UnitTests.Admin;

/// <summary>
/// GLF-88: <c>POST /api/genoses/{networkId}/position</c> — an operator places one genos on a tile.
///
/// <para><b>Two requirements make it a verb rather than a cheat.</b> The answer is <b>the tile the genos
/// actually stands on</b>, read back from the world (a caller must not be able to believe a move that did
/// not happen), and an impossible tile is <b>refused with the existing vocabulary</b> rather than silently
/// clamped — with the world untouched on every refusal path. And it is <b>admin-only</b>: the player
/// dialect has no teleport; a player walks.</para>
///
/// <para>Only the capability is asserted here: the placement and refusal rules can only be exercised on a
/// generated world, which is not a unit test, so they are not asserted in this project.</para>
/// </summary>
public sealed class AdminPlaceGenosTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_verb_is_admin_only_never_a_player_action()
    {
        // The capability must not become a player verb: the dialect has no teleport (GLF-85 is the walk).
        var method = typeof(GenosEndpoints).GetMethod(nameof(GenosEndpoints.PlaceGenos));
        Assert.NotNull(method);
        var authorize = method!.GetCustomAttributes<AuthorizeAttribute>().SingleOrDefault();
        Assert.NotNull(authorize);
        Assert.Equal(AuthPolicies.Admin, authorize!.Policy);
    }
}
