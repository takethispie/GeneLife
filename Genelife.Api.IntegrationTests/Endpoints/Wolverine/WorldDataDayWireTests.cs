using System.Net.Http.Headers;
using System.Text.Json;
using Genelife;
using Genelife.Api.Auth;
using Genelife.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Genelife.UnitTests.Endpoints.Wolverine;

/// <summary>
/// Item 43 on the REAL wire: <c>GET /api/data</c> carries <c>day</c> — the in-game day number, 1..the
/// month's length — so the HUD clock prints the day without a client-side copy of the calendar. It is
/// additive and optional (an old client ignores it) and it is town time, not money, so a player's
/// read keeps it while the balances stay redacted.
/// </summary>
[Trait("Category", "Integration")]
public sealed class WorldDataDayWireTests : IClassFixture<TestApplicationFactory>
{
    private readonly TestApplicationFactory factory;
    private readonly JwtTokenService tokenService;

    public WorldDataDayWireTests(TestApplicationFactory fixture)
    {
        factory = fixture;
        tokenService = factory.Services.GetRequiredService<JwtTokenService>();
    }

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    private HttpClient CreateClient(string token)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [Fact]
    public async Task The_world_read_carries_the_day_number()
    {
        var client = CreateClient(tokenService.CreateToken("admin-1", isAdmin: true).Token);

        var response = await client.GetAsync("/api/data", CancellationToken);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;

        Assert.True(root.TryGetProperty("day", out var dayElement), body);
        var day = dayElement.GetInt32();
        var tick = root.GetProperty("tick").GetInt64();

        // The published day IS the server calendar's day for the published tick.
        Assert.Equal(SimulationClock.Default.DayOfMonth(tick), day);
        Assert.InRange(day, 1, SimulationClock.Default.DaysPerMonth);
        Assert.Equal(SimulationClock.Default.MonthOfYear(tick), root.GetProperty("month").GetInt32());
    }

    [Fact]
    public async Task A_player_world_read_keeps_the_day_and_no_money()
    {
        var client = CreateClient(tokenService.CreateToken("player-1", isAdmin: false).Token);

        var response = await client.GetAsync("/api/data", CancellationToken);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        using var json = JsonDocument.Parse(body);

        Assert.True(json.RootElement.TryGetProperty("day", out _), body);
        Assert.DoesNotContain("walletBalance", body, StringComparison.Ordinal);
    }
}
