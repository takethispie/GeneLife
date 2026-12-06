using System.Security.Claims;
using System.Text.Json;
using Genelife.Api.Auth;
using Genelife.Api.DTOs;
using Genelife.Api.Endpoints.Wolverine;
using Genelife.Api.Services;
using Genelife.Api.Persistence;
using Microsoft.AspNetCore.Http;

namespace Genelife.UnitTests.Api;

/// <summary>
/// GLF-72, tested at the ROUTE (reopened 2026-12-04): <c>GET /api/data</c> as a player carries no
/// <c>walletBalance</c>, no <c>savingsBalance</c> and no <c>recentLedger</c>; as an admin it carries all
/// three.
///
/// <para><b>Why the route and not the helper.</b> The first version of this card was green because a test
/// called <c>WithoutPerGenosMoney()</c> directly — and the endpoint never called it, so the wire leaked
/// every genos' balance (the gate measured 720/720). A helper-level test proves a copy; only the route
/// proves the payload. So these tests call <see cref="WorldDataEndpoints.GetWorldData"/> with a principal
/// and serialise what it returns, with the API's own JSON conventions.</para>
/// </summary>
public sealed class WorldDataRouteMoneyTests
{
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_player_world_read_carries_no_money_on_the_wire()
    {
        using var world = new Fixture();
        var http = Caller(AuthRoles.Player);

        var status = WorldDataEndpoints.GetWorldData(world.Manager, http);
        var json = JsonSerializer.Serialize(status, WireJson);

        Assert.DoesNotContain("walletBalance", json, StringComparison.Ordinal);
        Assert.DoesNotContain("savingsBalance", json, StringComparison.Ordinal);
        Assert.DoesNotContain("recentLedger", json, StringComparison.Ordinal);

        // The town is still the town: identity, position and health are not money.
        Assert.Contains("\"genoses\"", json, StringComparison.Ordinal);
        Assert.Contains("\"health\"", json, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_operator_world_read_keeps_all_three_amounts()
    {
        using var world = new Fixture();
        var http = Caller(AuthRoles.Admin);

        var status = WorldDataEndpoints.GetWorldData(world.Manager, http);
        var json = JsonSerializer.Serialize(status, WireJson);

        Assert.Contains("\"walletBalance\"", json, StringComparison.Ordinal);
        Assert.Contains("\"recentLedger\"", json, StringComparison.Ordinal);

        // `savingsBalance` is per-genos data: it is on the wire for an operator whenever the life HAS
        // savings, and absent when the value is null — the same rule as the player's copy, minus the
        // redaction. Assert the rule, not a value this fixture may not have.
        var withSavings = status.Genoses.Where(genos => genos.SavingsBalance is not null).ToList();
        foreach (var genos in withSavings)
            Assert.Contains($"\"savingsBalance\":{genos.SavingsBalance!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}", json, StringComparison.Ordinal);

        // The operator's payload is the engine's payload, unredacted — not a redacted copy that happens
        // to still have money. (The timestamp differs per call, so compare the money, not the bytes.)
        var source = world.Manager.GetWorldData();
        Assert.Equal(source.Genoses.Count, status.Genoses.Count);
        for (var i = 0; i < source.Genoses.Count; i++)
        {
            Assert.Equal(source.Genoses[i].WalletBalance, status.Genoses[i].WalletBalance);
            Assert.Equal(source.Genoses[i].SavingsBalance, status.Genoses[i].SavingsBalance);
        }
        Assert.Equal(source.RecentLedger?.Count, status.RecentLedger?.Count);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_player_read_does_not_redact_what_the_operator_is_served_next()
    {
        using var world = new Fixture();

        _ = WorldDataEndpoints.GetWorldData(world.Manager, Caller(AuthRoles.Player));
        var admin = JsonSerializer.Serialize(
            WorldDataEndpoints.GetWorldData(world.Manager, Caller(AuthRoles.Admin)), WireJson);

        // The cached payload is shared: a player's read must be a copy, never an in-place edit.
        Assert.Contains("\"walletBalance\"", admin, StringComparison.Ordinal);
        Assert.Contains("\"recentLedger\"", admin, StringComparison.Ordinal);
    }

    /// <summary>A principal exactly as the API builds one: the role claim type is <c>role</c>.</summary>
    private static DefaultHttpContext Caller(string role)
    {
        var identity = new ClaimsIdentity(
            [new Claim(AuthClaimTypes.Role, role), new Claim(AuthClaimTypes.PlayerId, "glf72-player")],
            authenticationType: "test",
            nameType: AuthClaimTypes.PlayerId,
            roleType: AuthClaimTypes.Role);
        return new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
    }

    /// <summary>A running scaffold world with population, so the payload really carries balances.</summary>
    private sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            Engine = new SimulationEngine();
            Engine.Initialize();
            Engine.GeneratePopulation(20);
            Manager = new SimulationManager(Engine, new InMemorySnapshotStore());
        }

        public SimulationEngine Engine { get; }
        public SimulationManager Manager { get; }

        public void Dispose() => Engine.Shutdown();
    }

    private sealed class InMemorySnapshotStore : ISnapshotStore
    {
        public PersistedWorldState? Latest { get; set; }
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Save(PersistedWorldState state) => Latest = state;
        public PersistedWorldState? LoadLatest() => Latest;
        public void Clear() => Latest = null;

        public Task DropAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
