using System.Reflection;
using Genelife.Api.Auth;
using Genelife.Api.Endpoints.Wolverine;
using Microsoft.AspNetCore.Authorization;

namespace Genelife.UnitTests.Api;

/// <summary>
/// GLF-66, tested at the ROUTE: <c>GET /api/payslips/me</c> must be a player-policy route.
///
/// <para><b>Why the route and not the archive.</b> GLF-72's lesson is on the record: a helper-level test
/// proves a copy, only the route proves the payload. The payload itself can only be asserted against a
/// generated world, which is not a unit test; what belongs in this project is the route's capability,
/// which needs no world at all.</para>
/// </summary>
public sealed class PayslipRouteTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_payslips_route_is_player_policy_only()
    {
        var method = typeof(PayslipEndpoints).GetMethod(nameof(PayslipEndpoints.Me));

        Assert.NotNull(method);
        Assert.Null(method!.GetCustomAttribute<AllowAnonymousAttribute>());

        // Without a policy the API-wide fallback is RequireAuthenticatedUser, which any token satisfies —
        // exactly how the ledger read stayed open. The policy must be ON the route.
        var policies = method.GetCustomAttributes<AuthorizeAttribute>(inherit: false).ToList();
        var authorize = Assert.Single(policies);
        Assert.Equal(AuthPolicies.Player, authorize.Policy);
    }
}
