using System.Reflection;
using Genelife.Api.Auth;
using Genelife.Api.Endpoints.Wolverine;
using Microsoft.AspNetCore.Authorization;

namespace Genelife.UnitTests.Api;

/// <summary>
/// Item 67, tested at the ROUTE: <c>GET /api/household/ledger</c> must be a player-policy route.
///
/// <para>
/// <b>Why the route and not the helper.</b> GLF-72's lesson: a helper-level test proves a copy, only the
/// route proves the payload. Without a policy the API-wide fallback is RequireAuthenticatedUser, which any
/// token satisfies — exactly how the operator ledger read stayed open — so the policy is what belongs in
/// this project: it needs no world at all. The payload itself can only be asserted on a generated
/// household, which is not a unit test and is not asserted in this project.
/// </para>
/// </summary>
public sealed class HouseholdLedgerRouteTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_ledger_route_is_player_policy_only()
    {
        var method = typeof(HouseholdLedgerEndpoints).GetMethod(nameof(HouseholdLedgerEndpoints.Ledger));

        Assert.NotNull(method);
        Assert.Null(method!.GetCustomAttribute<AllowAnonymousAttribute>());

        // Without a policy the API-wide fallback is RequireAuthenticatedUser, which any token satisfies —
        // exactly how the operator ledger read stayed open. The policy must be ON the route.
        var policies = method.GetCustomAttributes<AuthorizeAttribute>(inherit: false).ToList();
        var authorize = Assert.Single(policies);
        Assert.Equal(AuthPolicies.Player, authorize.Policy);
    }
}
