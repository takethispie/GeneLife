using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Arch.Core;
using Genelife.Api.Auth;
using Genelife.Api.DTOs;
using Genelife.Api.Endpoints.Wolverine;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Economy;
using Genelife.Messages.Events;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Genelife.UnitTests.Api;

/// <summary>
/// GLF-66, tested at the ROUTE: <c>GET /api/payslips/me</c> answers with the CALLER's own last N pay
/// cycles, serialised, and a genos id in the request cannot move the answer.
///
/// <para><b>Why the route and not the archive.</b> GLF-72's lesson is on the record: a helper-level test
/// proves a copy, only the route proves the payload. So these tests call
/// <see cref="PayslipEndpoints.Me"/> with a <c>Player</c> principal and serialise what it returns with
/// the API's own JSON conventions. The one shipped helper the route could have got wrong — resolving the
/// life from the session instead of the request — is exercised here, not in a second implementation.</para>
///
/// <para><b>The second life's id.</b> The route takes no genos id at all, so the test puts one in the
/// query string — the exact claim a client could make — and asserts the serialised bytes do not move,
/// while the other life's payslips ARE in the archive and simply not served.</para>
/// </summary>
public sealed class PayslipRouteTests
{
    private const string PlayerId = "glf66-player";
    private const string OtherPlayerId = "glf66-other";
    private const ulong EmployerId = 9001;
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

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

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_player_reads_their_own_payslips_on_the_wire_newest_first()
    {
        using var world = new Fixture();

        world.Pay(world.OwnId, tick: 19_200, gross: 100, net: 75, tax: 20, employeePension: 5, employerPension: 7);
        world.Pay(world.OwnId, tick: 28_800, gross: 100, net: 35, tax: 9, employeePension: 2, employerPension: 3,
            unpaidGross: 54, unpaidNet: 40);

        var payload = Payload(PayslipEndpoints.Me(world.Engine, Caller(PlayerId)), take: 12);
        var json = JsonSerializer.Serialize(payload, WireJson);

        Assert.Equal(world.OwnId, payload.GenosNetworkId);
        Assert.Equal(2, payload.Payslips.Count);

        // Newest first: the second (short-paid) cycle is what a player looking now is asking about.
        Assert.Equal(28_800, payload.Payslips[0].PaidAtTick);
        // The engine's own posting period: the day is tick / TicksPerDay (9,600), the same
        // arithmetic PayrollSystem uses for WageDay.LastPaidDay at this tick.
        Assert.Equal(3, payload.Payslips[0].PeriodDay);
        Assert.Equal(54, payload.Payslips[0].UnpaidGrossCents);
        Assert.Equal(40, payload.Payslips[0].UnpaidNetCents);
        Assert.Equal(19_200, payload.Payslips[1].PaidAtTick);

        // Every §1 field is on the wire, named as the client will read it.
        Assert.Contains("\"employerNetworkId\":9001", json, StringComparison.Ordinal);
        Assert.Contains("\"periodDay\":3", json, StringComparison.Ordinal);
        Assert.Contains("\"grossCents\":100", json, StringComparison.Ordinal);
        Assert.Contains("\"incomeTaxCents\":9", json, StringComparison.Ordinal);
        Assert.Contains("\"employeePensionCents\":2", json, StringComparison.Ordinal);
        Assert.Contains("\"employerPensionCents\":3", json, StringComparison.Ordinal);
        Assert.Contains("\"netCents\":35", json, StringComparison.Ordinal);
        Assert.Contains("\"unpaidGrossCents\":54", json, StringComparison.Ordinal);
        Assert.Contains("\"unpaidNetCents\":40", json, StringComparison.Ordinal);
        Assert.Contains("\"paidAtTick\":28800", json, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_second_lifes_id_in_the_request_does_not_move_the_answer()
    {
        using var world = new Fixture();

        world.Pay(world.OwnId, tick: 19_200, gross: 100, net: 75, tax: 20, employeePension: 5, employerPension: 7);
        world.Pay(world.OtherId, tick: 19_200, gross: 7_777, net: 7_000, tax: 777, employeePension: 0, employerPension: 0);

        // The other life's document exists — so "the answer did not move" is not "the archive was empty".
        var other = world.Engine.BuildPayslips(world.OtherId, 12);
        Assert.Equal(7_777, Assert.Single(other!.Payslips).GrossCents);

        var baseline = JsonSerializer.Serialize(
            Payload(PayslipEndpoints.Me(world.Engine, Caller(PlayerId)), take: 12), WireJson);

        var http = Caller(PlayerId);
        http.Request.QueryString = new QueryString(
            $"?genosNetworkId={world.OtherId}&entityId={world.OtherId}&take=1000");
        var withClaim = JsonSerializer.Serialize(
            Payload(PayslipEndpoints.Me(world.Engine, http, take: 1000), take: 1000), WireJson);

        // No id the request can carry reaches the read: same bytes, same one payslip.
        Assert.Equal(baseline, withClaim);
        Assert.DoesNotContain("7777", withClaim, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_life_with_no_pay_cycles_gets_an_empty_list_not_a_missing_document()
    {
        using var world = new Fixture();

        var payload = Payload(PayslipEndpoints.Me(world.Engine, Caller(PlayerId)), take: 12);

        Assert.Equal(world.OwnId, payload.GenosNetworkId);
        Assert.Empty(payload.Payslips);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_window_is_the_archives_bound_and_never_another_lifes()
    {
        using var world = new Fixture();

        for (var day = 1; day <= 20; day++)
            world.Pay(world.OwnId, tick: day * 9_600, gross: 100 + day, net: 75, tax: 20, employeePension: 5, employerPension: 7);

        var payload = Payload(PayslipEndpoints.Me(world.Engine, Caller(PlayerId), take: 1000), take: 1000);

        Assert.Equal(PayslipArchive.CapacityPerGenos, payload.Payslips.Count);
        Assert.Equal(20 * 9_600, payload.Payslips[0].PaidAtTick);
        Assert.Equal((20 - PayslipArchive.CapacityPerGenos + 1) * 9_600, payload.Payslips[^1].PaidAtTick);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_archive_is_fed_from_the_WagesPaid_the_tick_collects()
    {
        using var world = new Fixture();
        const ulong stranger = 999_999_001;

        world.Engine.Economy!.Emit(new WagesPaid(
            EmployerId, stranger, 100, 75, 20, 5, 7, 0, 0, Tick: 9_600));
        world.Engine.Tick(1f / 20f);

        var payload = world.Engine.BuildPayslips(stranger, 12);
        var payslip = Assert.Single(payload!.Payslips);
        Assert.Equal(100, payslip.GrossCents);
        Assert.Equal(5, payslip.EmployeePensionCents);
        Assert.Equal(7, payslip.EmployerPensionCents);

        // ...and the route still serves only its own caller's: the stranger's wage is not on it.
        var own = Payload(PayslipEndpoints.Me(world.Engine, Caller(PlayerId)), take: 12);
        Assert.DoesNotContain(own.Payslips, p => p.GrossCents == 100 && p.EmployeePensionCents == 5);
    }

    private static PlayerPayslipsStatus Payload(IResult result, int take) =>
        Assert.IsType<Ok<PlayerPayslipsStatus>>(result).Value!;

    /// <summary>A principal exactly as the API builds one: the role claim type is <c>role</c>.</summary>
    private static DefaultHttpContext Caller(string playerId)
    {
        var identity = new ClaimsIdentity(
            [new Claim(AuthClaimTypes.Role, AuthRoles.Player), new Claim(AuthClaimTypes.PlayerId, playerId)],
            authenticationType: "test",
            nameType: AuthClaimTypes.PlayerId,
            roleType: AuthClaimTypes.Role);
        return new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
    }

    private sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            Engine = new SimulationEngine();
            Engine.Initialize();
            Engine.GeneratePopulation(60);

            OwnId = Engine.EnsurePlayerGenos(PlayerId);
            Assert.NotEqual(0UL, OwnId);

            // A real second life: any genos in the world that is not the caller's.
            OtherId = Engine.ExecuteWithWorld(world =>
            {
                var id = 0UL;
                world.Query(new QueryDescription().WithAll<NetworkId>(), (ref NetworkId networkId) =>
                {
                    if (id == 0 && networkId.Value != OwnId)
                        id = networkId.Value;
                });
                return id;
            });
            Assert.NotEqual(0UL, OtherId);
            Assert.NotEqual(OwnId, OtherId);
        }

        public SimulationEngine Engine { get; }
        public ulong OwnId { get; }
        public ulong OtherId { get; }

        public void Pay(
            ulong genosId, long tick, long gross, long net, long tax, long employeePension, long employerPension,
            long unpaidGross = 0, long unpaidNet = 0) =>
            Engine.Economy!.Payslips.Record(new WagesPaid(
                EmployerId, genosId, gross, net, tax, employeePension, employerPension, unpaidGross, unpaidNet, tick));

        public void Dispose() => Engine.Shutdown();
    }
}
