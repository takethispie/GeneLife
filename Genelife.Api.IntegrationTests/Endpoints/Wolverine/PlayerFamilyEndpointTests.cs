using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Genelife.Api.Auth;
using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Genelife.UnitTests.Endpoints.Wolverine;

/// <summary>
/// D-V8-2 as reversed on 2026-12-05: a player may read <b>any</b> genos's published detail — the
/// household (members' names and cause lines) and the one genos's traits and relationships — not only
/// their own. The route names the genos it serves, and the caller's identity is not consulted; the only
/// refusal left is that the genos (or its household) does not exist, which is a <c>404</c>.
/// <c>403 not_owner</c> is gone from these paths.
///
/// <para>
/// The rest of the admin composition surface
/// (<see cref="Genelife.Api.Endpoints.Wolverine.FamilyEndpoints"/>) — the paged list and the trait
/// distribution — stays admin-only; these are player-policy routes, not loosened operator ones.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class PlayerFamilyEndpointTests : IClassFixture<TestApplicationFactory>
{
    private readonly TestApplicationFactory factory;
    private readonly JwtTokenService tokenService;

    public PlayerFamilyEndpointTests(TestApplicationFactory fixture)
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

    private string PlayerToken(string playerId = "family-player") =>
        tokenService.CreateToken(playerId, isAdmin: false).Token;

    private string AdminToken() => tokenService.CreateToken("family-admin", isAdmin: true).Token;

    private static Task EnsureSimulationRunning(HttpClient client) =>
        SimulationTestHelpers.EnsureSimulationRunningAsync(client, CancellationToken);

    [Fact]
    public async Task The_household_read_requires_authentication()
    {
        await EnsureSimulationRunning(CreateClient(AdminToken()));

        var response = await CreateClient().GetAsync("/api/family/genoses/1/household", CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_player_reads_another_players_household_and_is_not_refused_for_not_owning_it()
    {
        // The reversal: the route's genos is served to any authenticated player. Before 2026-12-05 this
        // was 403 not_owner, and that refusal is what the HUD rendered as "refused - not permitted".
        await EnsureSimulationRunning(CreateClient(AdminToken()));

        var engine = factory.Services.GetRequiredService<SimulationEngine>();

        const string callerId = "family-player-caller";
        const string otherId = "family-player-other";
        engine.EnsurePlayerGenos(callerId);
        engine.EnsurePlayerGenos(otherId);

        var callerOwn = engine.GetPlayerGenosNetworkId(callerId);
        var other = engine.GetPlayerGenosNetworkId(otherId);
        Assert.True(callerOwn != 0, "the fixture did not create a genos for the caller");
        Assert.True(other != 0, "the fixture did not create a genos for the other player");
        Assert.NotEqual(callerOwn, other);

        var response = await CreateClient(PlayerToken(callerId))
            .GetAsync($"/api/family/genoses/{other}/household", CancellationToken);

        Assert.True(
            response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound,
            $"A genos the caller does not control must be served or reported missing, got {(int)response.StatusCode}");

        if (response.StatusCode == HttpStatusCode.OK)
        {
            var household = await response.Content.ReadFromJsonAsync<PlayerHouseholdStatus>(cancellationToken: CancellationToken);
            Assert.NotNull(household);
            Assert.Contains(household!.Members, member => member.GenosNetworkId == other);
        }
    }

    [Fact]
    public async Task A_genos_that_does_not_exist_is_a_404_with_a_plain_message()
    {
        // A missing genos is a fact about the world, not a refusal about the caller: 404 with a message,
        // never 403, and the message names no other household.
        await EnsureSimulationRunning(CreateClient(AdminToken()));

        const string playerId = "family-player-missing";
        var client = CreateClient(PlayerToken(playerId));

        var engine = factory.Services.GetRequiredService<SimulationEngine>();
        engine.EnsurePlayerGenos(playerId);
        var own = engine.GetPlayerGenosNetworkId(playerId);
        Assert.True(own != 0, "the fixture did not create a genos for the caller");
        var missing = own + 1_000_000UL;

        var response = await client.GetAsync($"/api/family/genoses/{missing}/household", CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("message", await response.Content.ReadAsStringAsync(CancellationToken));
    }

    [Fact]
    public async Task A_player_reads_another_players_genos_detail_and_its_traits()
    {
        // The second half of the reversal: GET /api/family/genoses/{genosId} was admin-only, so a player
        // reading a genos they do not control was refused and the sheet could show neither traits nor
        // relationships. It is now a player read of the route's genos.
        await EnsureSimulationRunning(CreateClient(AdminToken()));

        var engine = factory.Services.GetRequiredService<SimulationEngine>();

        const string callerId = "family-detail-caller";
        const string otherId = "family-detail-other";
        engine.EnsurePlayerGenos(callerId);
        engine.EnsurePlayerGenos(otherId);

        var callerOwn = engine.GetPlayerGenosNetworkId(callerId);
        var other = engine.GetPlayerGenosNetworkId(otherId);
        Assert.True(callerOwn != 0, "the fixture did not create a genos for the caller");
        Assert.True(other != 0, "the fixture did not create a genos for the other player");
        Assert.NotEqual(callerOwn, other);

        var client = CreateClient(PlayerToken(callerId));
        var response = await client.GetAsync($"/api/family/genoses/{other}", CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var detail = await response.Content.ReadFromJsonAsync<FamilyGenosDetailStatus>(cancellationToken: CancellationToken);
        Assert.NotNull(detail);
        Assert.Equal(other, detail!.Genos.NetworkId);

        var missing = await client.GetAsync($"/api/family/genoses/{other + 1_000_000UL}", CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task A_player_still_reads_their_own_household()
    {
        // The read that D-V8-2 always allowed keeps working, and it is the same shape as any other
        // genos's: household, unit, property, tick, and the members' names.
        await EnsureSimulationRunning(CreateClient(AdminToken()));

        const string playerId = "family-player-own";
        var client = CreateClient(PlayerToken(playerId));

        var engine = factory.Services.GetRequiredService<SimulationEngine>();
        engine.EnsurePlayerGenos(playerId);
        var own = engine.GetPlayerGenosNetworkId(playerId);
        Assert.True(own != 0, "the fixture did not create a genos for the caller");

        var response = await client.GetAsync($"/api/family/genoses/{own}/household", CancellationToken);

        Assert.True(
            response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound,
            $"Expected the caller's own household read to be served, got {(int)response.StatusCode}");

        if (response.StatusCode == HttpStatusCode.OK)
        {
            var household = await response.Content.ReadFromJsonAsync<PlayerHouseholdStatus>(cancellationToken: CancellationToken);
            Assert.NotNull(household);
            Assert.All(household!.Members, member => Assert.False(string.IsNullOrWhiteSpace(member.Name)));
            Assert.Contains(household.Members, member => member.GenosNetworkId == own);
        }
    }
}
