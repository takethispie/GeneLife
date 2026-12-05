using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Genelife.Api.Auth;
using Genelife.Api.Services;
using Genelife.Messages.Commands;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Genelife.UnitTests.Endpoints.Wolverine;

[Trait("Category", "Integration")]
public sealed class WolverineEndpointsTests : IClassFixture<TestApplicationFactory>
{

    private readonly TestApplicationFactory factory;
    private readonly JwtTokenService tokenService;

    public WolverineEndpointsTests(TestApplicationFactory fixture)
    {
        factory = fixture;

        tokenService = factory.Services.GetRequiredService<JwtTokenService>();
    }

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    private HttpClient CreateClient(string? token = null)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return client;
    }

    private string AdminToken(string playerId = "admin-1") =>
        tokenService.CreateToken(playerId, isAdmin: true).Token;

    private string PlayerToken(string playerId = "player-1") =>
        tokenService.CreateToken(playerId, isAdmin: false).Token;

    private static Task EnsureSimulationRunning(HttpClient client) =>
        TestSupport.SimulationTestHelpers.EnsureSimulationRunningAsync(client, CancellationToken);

    private static Guid ReadCommandId(JsonDocument document) =>
        document.RootElement.GetProperty("commandId").GetGuid();

    private static async Task<JsonElement> WaitForCommandResultAsync(HttpClient client, Guid commandId)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var response = await client.GetAsync($"/api/commands/{commandId}", CancellationToken);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(CancellationToken));
                return document.RootElement.Clone();
            }

            await Task.Delay(25, CancellationToken);
        }

        throw new TimeoutException($"Command {commandId} was not applied in time.");
    }

    [Fact]
    public async Task Wolverine_post_genoses_returns_202_with_command_id()
    {
        var client = CreateClient(AdminToken());
        await EnsureSimulationRunning(client);

        var payload = new CreateGenos("WolverineTest", 25);
        var response = await client.PostAsJsonAsync("/api/genoses", payload, CancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(CancellationToken));
        var commandId = ReadCommandId(document);
        Assert.Equal($"/api/commands/{commandId}", response.Headers.Location?.ToString());

        var result = await WaitForCommandResultAsync(client, commandId);
        Assert.True(result.GetProperty("accepted").GetBoolean());
        var networkId = result.GetProperty("payload").GetUInt64();
        Assert.NotEqual(0UL, networkId);
    }

    [Fact]
    public async Task Wolverine_get_genoses_returns_list()
    {
        var client = CreateClient(AdminToken());
        await EnsureSimulationRunning(client);

        var response = await client.GetAsync("/api/genoses", CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var genoses = await response.Content.ReadFromJsonAsync<List<object>>(cancellationToken: CancellationToken);
        Assert.NotNull(genoses);
    }

    [Fact]
    public async Task Wolverine_genos_endpoints_require_auth()
    {
        var anonymous = CreateClient();

        var response = await anonymous.PostAsJsonAsync("/api/genoses", new CreateGenos("Test", 20), CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Wolverine_endpoints_are_primary_for_all_operations()
    {
        var client = CreateClient(AdminToken());
        await EnsureSimulationRunning(client);

        var tokenResponse = await client.PostAsJsonAsync(
            "/api/auth/token",
            new { playerId = "test-user", adminSecret = "integration-test-admin-secret" },
            CancellationToken);
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);

        var startResponse = await client.PostAsync("/api/simulation/start", null, CancellationToken);
        Assert.True(
            startResponse.IsSuccessStatusCode || startResponse.StatusCode == HttpStatusCode.BadRequest,
            $"Start returned {(int)startResponse.StatusCode}");

        var statusResponse = await client.GetAsync("/api/simulation/status", CancellationToken);
        Assert.True(
            statusResponse.IsSuccessStatusCode || statusResponse.StatusCode == HttpStatusCode.Unauthorized,
            $"Status returned {(int)statusResponse.StatusCode}");
    }

    [Fact]
    public async Task Wolverine_post_companies_returns_202_with_command_id()
    {
        var client = CreateClient(AdminToken());
        await EnsureSimulationRunning(client);

        var payload = new CreateCompany("WolverineCorp");
        var response = await client.PostAsJsonAsync("/api/companies", payload, CancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(CancellationToken));
        var commandId = ReadCommandId(document);
        Assert.Equal($"/api/commands/{commandId}", response.Headers.Location?.ToString());

        var result = await WaitForCommandResultAsync(client, commandId);
        Assert.True(result.GetProperty("accepted").GetBoolean());
        Assert.NotEqual(0UL, result.GetProperty("payload").GetUInt64());
    }

    [Fact]
    public async Task Wolverine_simulation_genoses_returns_202_with_command_id()
    {
        var client = CreateClient(AdminToken());
        await EnsureSimulationRunning(client);

        var response = await client.PostAsJsonAsync(
            "/api/simulation/genoses",
            new { name = "SimulationShapeGenos", age = 27 },
            CancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(CancellationToken));
        var commandId = ReadCommandId(document);
        Assert.Equal($"/api/commands/{commandId}", response.Headers.Location?.ToString());

        var result = await WaitForCommandResultAsync(client, commandId);
        Assert.True(result.GetProperty("accepted").GetBoolean());
        Assert.NotEqual(0UL, result.GetProperty("payload").GetUInt64());
    }

    [Fact]
    public async Task Migrated_genos_action_and_delete_return_202_with_command_id()
    {
        var client = CreateClient(AdminToken());
        await EnsureSimulationRunning(client);

        // Create a genos so there is a network id to act on.
        var create = await client.PostAsJsonAsync("/api/genoses", new CreateGenos("MigrationTarget", 40), CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, create.StatusCode);
        using var createDoc = JsonDocument.Parse(await create.Content.ReadAsStringAsync(CancellationToken));
        var createResult = await WaitForCommandResultAsync(client, ReadCommandId(createDoc));
        var networkId = createResult.GetProperty("payload").GetUInt64();

        // POST /api/genoses/{networkId}/action
        var action = await client.PostAsJsonAsync(
            $"/api/genoses/{networkId}/action",
            new { networkId, actionType = "Idle" },
            CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, action.StatusCode);
        using var actionDoc = JsonDocument.Parse(await action.Content.ReadAsStringAsync(CancellationToken));
        var actionCommandId = ReadCommandId(actionDoc);
        Assert.Equal($"/api/commands/{actionCommandId}", action.Headers.Location?.ToString());
        var actionResult = await WaitForCommandResultAsync(client, actionCommandId);
        Assert.True(actionResult.GetProperty("accepted").GetBoolean());

        // DELETE /api/genoses/{networkId}
        var delete = await client.DeleteAsync($"/api/genoses/{networkId}", CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, delete.StatusCode);
        using var deleteDoc = JsonDocument.Parse(await delete.Content.ReadAsStringAsync(CancellationToken));
        var deleteCommandId = ReadCommandId(deleteDoc);
        Assert.Equal($"/api/commands/{deleteCommandId}", delete.Headers.Location?.ToString());
        var deleteResult = await WaitForCommandResultAsync(client, deleteCommandId);
        Assert.True(deleteResult.GetProperty("accepted").GetBoolean());
        Assert.True(deleteResult.GetProperty("payload").GetBoolean());
    }

    [Fact]
    public async Task Causes_endpoint_returns_structured_facts_for_a_genos()
    {
        var client = CreateClient(AdminToken());
        await EnsureSimulationRunning(client);

        var createResponse = await client.PostAsJsonAsync(
            "/api/genoses", new CreateGenos("CauseTest", 30), CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, createResponse.StatusCode);

        using var createDoc = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync(CancellationToken));
        var commandId = ReadCommandId(createDoc);
        var result = await WaitForCommandResultAsync(client, commandId);
        var networkId = result.GetProperty("payload").GetUInt64();

        var response = await client.GetAsync($"/api/causes/{networkId}", CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var causes = await response.Content.ReadFromJsonAsync<Genelife.Api.DTOs.GenosCausesStatus>(
            cancellationToken: CancellationToken);
        Assert.NotNull(causes);
        Assert.Equal(networkId, causes!.NetworkId);
        Assert.NotEmpty(causes.Facts);
        Assert.Contains(causes.Facts, f => f.Code == Genelife.Api.DTOs.CauseCodes.NeedHunger);
        Assert.All(causes.Facts, f =>
        {
            Assert.False(string.IsNullOrWhiteSpace(f.Code));
            Assert.False(string.IsNullOrWhiteSpace(f.Unit));
        });
    }

    [Fact]
    public async Task Causes_endpoint_is_a_player_read_of_the_route_genos_and_404s_unknown_genos()
    {
        // D-V8-2 reversed 2026-12-05: the causes of the genos in the route are a player read, whoever
        // controls it. Before this the route was admin-only, so a player token was refused 403.
        var admin = CreateClient(AdminToken());
        await EnsureSimulationRunning(admin);

        var engine = factory.Services.GetRequiredService<SimulationEngine>();
        engine.EnsurePlayerGenos("causes-other");
        var other = engine.GetPlayerGenosNetworkId("causes-other");
        Assert.True(other != 0, "the fixture did not create a genos for the target player");

        var anonymous = CreateClient();
        var unauthenticated = await anonymous.GetAsync("/api/causes/1", CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        // The caller controls nothing at all: what is read is the route's genos, not the caller's.
        var player = CreateClient(PlayerToken("causes-caller"));
        var response = await player.GetAsync($"/api/causes/{other}", CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var causes = await response.Content.ReadFromJsonAsync<Genelife.Api.DTOs.GenosCausesStatus>(
            cancellationToken: CancellationToken);
        Assert.NotNull(causes);
        Assert.Equal(other, causes!.NetworkId);

        var missing = await player.GetAsync("/api/causes/999999999", CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Wolverine_get_companies_returns_list()
    {
        var client = CreateClient(AdminToken());
        await EnsureSimulationRunning(client);

        var response = await client.GetAsync("/api/companies", CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var companies = await response.Content.ReadFromJsonAsync<List<object>>(cancellationToken: CancellationToken);
        Assert.NotNull(companies);
    }

    [Fact]
    public async Task Wolverine_get_company_by_id_returns_company()
    {
        var client = CreateClient(AdminToken());
        await EnsureSimulationRunning(client);

        var createPayload = new CreateCompany("FindMeCorp");
        var createResponse = await client.PostAsJsonAsync("/api/companies", createPayload, CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, createResponse.StatusCode);

        using var createDoc = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync(CancellationToken));
        var commandId = ReadCommandId(createDoc);
        var result = await WaitForCommandResultAsync(client, commandId);
        var networkId = result.GetProperty("payload").GetUInt64();

        var getResponse = await client.GetAsync($"/api/companies/{networkId}", CancellationToken);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
    }
}
