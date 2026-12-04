using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Genelife.Api.Auth;
using Genelife.Api.Services;
using Genelife.Components.Finance;
using Genelife.Values;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Genelife.UnitTests.Endpoints.Wolverine;

/// <summary>
/// GLF-65: the ledger ring buffer is an OPERATOR fact. A player token may not read it — neither for
/// another genos (the card's defect: <c>entityId</c> was any id) nor for the whole town (<c>entityId</c>
/// omitted, which is the same buffer with everyone's movements in it).
///
/// <para>The second half of the class guards the same buffer on the ONE other route that serves it:
/// <c>/api/data</c> publishes <c>recentLedger</c> to a Player-policy audience, and that field is now
/// empty for a player. One entry is recorded directly into the ring buffer first, so "empty for a
/// player" is proved against a NON-empty buffer — otherwise the assertion would pass on a test world
/// that simply had no money movement yet.</para>
///
/// <para>Needs a live database (the shared <see cref="TestApplicationFactory"/>), so it runs locally
/// rather than in CI; the CI-visible pin on the route's policy is
/// <c>Genelife.Domain.Tests/Api/EconomyLedgerRoutePolicyTests.cs</c>.</para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class EconomyLedgerAuthorizationTests : IClassFixture<TestApplicationFactory>
{
    /// <summary>A genos the player does not own. The policy refuses before ownership is ever examined.</summary>
    private const ulong VictimGenos = 4242;

    /// <summary>Fixed, so seeding twice (any test may run first) records one entry, not two.</summary>
    private static readonly Guid SeededTransactionId = new("65e5e000-0000-4000-8000-000000000065");

    private readonly TestApplicationFactory factory;
    private readonly JwtTokenService tokenService;

    public EconomyLedgerAuthorizationTests(TestApplicationFactory fixture)
    {
        factory = fixture;
        tokenService = factory.Services.GetRequiredService<JwtTokenService>();
    }

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    private HttpClient CreateClient(string? token = null)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private string PlayerToken() => tokenService.CreateToken("ledger-player", isAdmin: false).Token;
    private string AdminToken() => tokenService.CreateToken("ledger-admin", isAdmin: true).Token;

    /// <summary>
    /// Put one money movement into the ring buffer, naming <see cref="VictimGenos"/>. This is the fact
    /// the exposure was about: someone else's wallet moved, and the buffer says so.
    /// </summary>
    private void SeedOneLedgerEntry()
    {
        var engine = factory.Services.GetRequiredService<SimulationEngine>();
        if (!engine.IsRunning)
            engine.Initialize();

        engine.Economy!.Ledger.Record(
            SeededTransactionId,
            tick: 7,
            kind: LedgerKind.WagesPaid,
            fromNetworkId: 9001,
            toNetworkId: VictimGenos,
            amount: Money.FromUnits(12.34m),
            reference: "test.wages",
            memo: "glf65-seed");
    }

    [Fact]
    public async Task Anonymous_reader_is_refused()
    {
        var response = await CreateClient().GetAsync(
            $"/api/economy/ledger?entityId={VictimGenos}", CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_player_cannot_read_another_genos_ledger()
    {
        SeedOneLedgerEntry();

        var response = await CreateClient(PlayerToken()).GetAsync(
            $"/api/economy/ledger?entityId={VictimGenos}", CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_player_cannot_read_the_whole_town_ledger()
    {
        SeedOneLedgerEntry();

        var response = await CreateClient(PlayerToken()).GetAsync("/api/economy/ledger", CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task An_admin_still_reads_that_genos_ledger()
    {
        SeedOneLedgerEntry();

        var response = await CreateClient(AdminToken()).GetAsync(
            $"/api/economy/ledger?entityId={VictimGenos}", CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(CancellationToken));
        var entries = document.RootElement.EnumerateArray().ToList();
        Assert.Contains(entries, entry =>
            entry.TryGetProperty("memo", out var memo) && memo.GetString() == "glf65-seed");
    }

    [Fact]
    public async Task A_player_world_read_carries_no_operator_ledger()
    {
        SeedOneLedgerEntry();

        var response = await CreateClient(PlayerToken()).GetAsync("/api/data", CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(CancellationToken));
        var ledger = document.RootElement.GetProperty("recentLedger");
        Assert.Equal(JsonValueKind.Array, ledger.ValueKind);
        Assert.Empty(ledger.EnumerateArray());
    }

    [Fact]
    public async Task An_admin_world_read_still_carries_the_operator_ledger()
    {
        SeedOneLedgerEntry();

        var response = await CreateClient(AdminToken()).GetAsync("/api/data", CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(CancellationToken));
        var ledger = document.RootElement.GetProperty("recentLedger");
        Assert.Contains(ledger.EnumerateArray(), entry =>
            entry.TryGetProperty("memo", out var memo) && memo.GetString() == "glf65-seed");
    }
}