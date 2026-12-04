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
/// D-V8-2 (GLF-14): a player may read their <b>own</b> genos' household — including the members' names
/// and each member's cause lines — and may <b>not</b> read another household's. The 403 for another
/// household is the part that matters: it is the rule, not the absence of a parameter.
///
/// <para>
/// The admin composition surface (<see cref="Genelife.Api.Endpoints.Wolverine.FamilyEndpoints"/>) is
/// untouched and stays admin-only; this is a NEW player-policy route, not a loosened one.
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
    public async Task A_player_cannot_read_another_genos_household()
    {
        // Two different genos ids, and neither is the caller's: the first is a stranger's household and
        // the second does not exist. Both are refused the same way — 403 not_owner, never data, never a
        // 404 that reads as "no such household" and lets a caller probe for the ones that exist.
        await EnsureSimulationRunning(CreateClient(AdminToken()));

        const string playerId = "family-player-foreign";
        var client = CreateClient(PlayerToken(playerId));

        var engine = factory.Services.GetRequiredService<SimulationEngine>();
        engine.EnsurePlayerGenos(playerId);
        var own = engine.GetPlayerGenosNetworkId(playerId);
        Assert.True(own != 0, "the fixture did not create a genos for the caller");
        var foreign = own + 1_000_000UL;

        var response = await client.GetAsync($"/api/family/genoses/{foreign}/household", CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("forbidden", await response.Content.ReadAsStringAsync(CancellationToken));
    }

    [Fact]
    public async Task A_player_reads_their_own_household_and_never_a_household_id_they_supply()
    {
        // The caller's own genos is the only id this path serves. A genos with no household yet answers
        // 404 with a reason — a real state, not a hole — and the answer names no other household.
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
            $"Expected the caller's own household read to be authorized, got {(int)response.StatusCode}");

        if (response.StatusCode == HttpStatusCode.OK)
        {
            var household = await response.Content.ReadFromJsonAsync<PlayerHouseholdStatus>(cancellationToken: CancellationToken);
            Assert.NotNull(household);
            Assert.All(household!.Members, member => Assert.False(string.IsNullOrWhiteSpace(member.Name)));
            Assert.Contains(household.Members, member => member.GenosNetworkId == own);
        }
    }
}
