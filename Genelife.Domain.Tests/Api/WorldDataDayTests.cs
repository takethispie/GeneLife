using System.Security.Claims;
using System.Text.Json;
using Genelife;
using Genelife.Api.Auth;
using Genelife.Api.DTOs;
using Genelife.Api.Endpoints.Wolverine;
using Genelife.Api.Services;
using Genelife.Api.Persistence;
using Microsoft.AspNetCore.Http;

namespace Genelife.UnitTests.Api;

/// <summary>
/// Item 43 at the ROUTE: <c>GET /api/data</c> publishes the in-game day number, so the HUD clock can
/// print it without a client-side copy of the calendar. The field is additive and optional — an old
/// client ignores it — and a day is town time, not money, so the player's redacted copy keeps it.
/// </summary>
public sealed class WorldDataDayTests
{
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void TheWorldReadPublishesTheDayNumber()
    {
        using var world = new Fixture();

        var status = WorldDataEndpoints.GetWorldData(world.Manager, Caller(AuthRoles.Admin));

        Assert.Equal(SimulationClock.Default.DayOfMonth(status.Tick), status.Day);
        Assert.InRange(status.Day, 1, SimulationClock.Default.DaysPerMonth);
        Assert.Contains($"\"day\":{status.Day}", JsonSerializer.Serialize(status, WireJson), StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void APlayerWorldReadKeepsTheDay()
    {
        using var world = new Fixture();

        var status = WorldDataEndpoints.GetWorldData(world.Manager, Caller(AuthRoles.Player));
        var json = JsonSerializer.Serialize(status, WireJson);

        // The day is not redacted with the money: a player's clock reads the same town time.
        Assert.Contains($"\"day\":{status.Day}", json, StringComparison.Ordinal);
        Assert.DoesNotContain("walletBalance", json, StringComparison.Ordinal);
    }

    private static DefaultHttpContext Caller(string role)
    {
        var identity = new ClaimsIdentity(
            [new Claim(AuthClaimTypes.Role, role), new Claim(AuthClaimTypes.PlayerId, "item43-player")],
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
