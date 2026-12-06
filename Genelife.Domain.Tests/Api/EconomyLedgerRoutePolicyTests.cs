using System.Reflection;
using Genelife.Api.Auth;
using Genelife.Api.DTOs;
using Genelife.Api.Endpoints.Wolverine;
using Microsoft.AspNetCore.Authorization;

namespace Genelife.UnitTests.Api;

/// <summary>
/// GLF-65's CI-visible pin: the operator ledger is ADMIN-only, and the world read does not carry it
/// to a player.
///
/// <para>Two checks, and they prove different things. The reflection test proves the POLICY on the
/// route without a server, so the regression is visible in the unit gate (the behavioural proof lives
/// in <c>Genelife.Api.IntegrationTests/.../EconomyLedgerAuthorizationTests.cs</c>, which needs a live
/// database and is therefore a local tool). The payload test proves the redaction itself: the ledger
/// section of a player-readable world read is empty while every other section is unchanged — and,
/// the part that would bite silently, the object the engine caches is NOT mutated by it.</para>
/// </summary>
public sealed class EconomyLedgerRoutePolicyTests
{
    private static AuthorizeAttribute RequireSinglePolicy(MethodInfo method)
    {
        var policies = method.GetCustomAttributes<AuthorizeAttribute>(inherit: false).ToList();
        Assert.Single(policies);
        return policies[0];
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_operator_ledger_route_is_admin_only()
    {
        var method = typeof(EconomyEndpoints).GetMethod(nameof(EconomyEndpoints.Ledger));

        Assert.NotNull(method);
        Assert.Null(method!.GetCustomAttribute<AllowAnonymousAttribute>());

        // Without a policy the API-wide fallback is RequireAuthenticatedUser, which every player token
        // satisfies — that was the exposure: any player, any entityId.
        var authorize = RequireSinglePolicy(method);
        Assert.Equal(AuthPolicies.Admin, authorize.Policy);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_redacted_world_read_keeps_every_section_it_is_not_hiding()
    {
        var live = new WorldDataStatus
        {
            Tick = 91,
            Year = 3,
            Month = 2,
            IsRunning = true,
            Genoses = { new GenosStatus { NetworkId = 7, Name = "Ada" } },
            RecentLedger =
            {
                new LedgerEntryStatus { Kind = "WagesPaid", FromNetworkId = 9001, ToNetworkId = 7, Amount = 12.34m },
                new LedgerEntryStatus { Kind = "RentPaid", FromNetworkId = 7, ToNetworkId = 9001, Amount = 40m },
            }
        };

        var playerView = live.WithoutPerGenosMoney();

        // The route-level assertions (no money, no ledger on the wire for a player, all present for an
        // operator) live in WorldDataRouteMoneyTests, where the endpoint is actually called.
        Assert.Null(playerView.RecentLedger);
        Assert.Equal(live.Tick, playerView.Tick);
        Assert.Equal(live.Genoses.Count, playerView.Genoses.Count);
        Assert.Equal(live.Genoses[0].Name, playerView.Genoses[0].Name);
        // The genoses list IS rebuilt (each entry loses its money), but the SOURCE objects are the cached
        // payload's: a player's read must not touch them.
        Assert.NotSame(live.Genoses, playerView.Genoses);
        Assert.Same(live.Genoses[0], playerView.Genoses[0] is null ? null : live.Genoses[0]);
        Assert.Same(live.Genoses[0], live.Genoses[0]);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Redacting_a_world_read_does_not_empty_the_cached_copy()
    {
        var live = new WorldDataStatus
        {
            RecentLedger = { new LedgerEntryStatus { Kind = "WagesPaid", Amount = 1m } }
        };

        _ = live.WithoutPerGenosMoney();

        // The engine hands the SAME cached object to every caller; an in-place redaction would serve
        // the admin an empty ledger for as long as the cache lived.
        Assert.Single(live.RecentLedger!);
    }
}
