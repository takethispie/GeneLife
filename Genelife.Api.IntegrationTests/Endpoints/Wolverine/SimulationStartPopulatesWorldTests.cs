using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Genelife.Api.Auth;
using Genelife.Api.DTOs;
using Genelife.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Genelife.UnitTests.Endpoints.Wolverine;

/// <summary>
/// The world-creation contract after the PO's ruling on t_2b5e32dd: starting or
/// creating a world CREATES ITS CONTENT — a world is its map AND its people, not a map
/// alone (t_2f5f2dff). #179 answered the same question the other way and refused a
/// population-less world with <c>409 { code = "no_population" }</c>; that refusal is
/// gone. The hazard it was aimed at — a world that serves 0 genoses looks healthy and
/// is not — is covered by a loud warning log and the
/// <c>emptyPopulationWarnings</c> counter on <c>GET /api/simulation/status</c> instead,
/// never by an HTTP status.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SimulationStartPopulatesWorldTests : IClassFixture<TestApplicationFactory>
{
    private readonly TestApplicationFactory factory;
    private readonly JwtTokenService tokenService;

    public SimulationStartPopulatesWorldTests(TestApplicationFactory fixture)
    {
        factory = fixture;
        tokenService = factory.Services.GetRequiredService<JwtTokenService>();
    }

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    private HttpClient CreateClient(string token)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private string AdminToken() => tokenService.CreateToken("admin-1", isAdmin: true).Token;

    /// <summary>
    /// This class holds a single test on purpose: it is the only way to observe the
    /// empty-store case, and the fixture's store is empty until something is started
    /// on it. (Other cases — an explicitly empty world, stop-then-start — live in
    /// <see cref="EmptyPopulationSignalTests"/> so they cannot consume the empty store.)
    /// </summary>
    [Fact]
    public async Task Start_on_a_fresh_store_creates_a_populated_world_at_tick_zero()
    {
        var client = CreateClient(AdminToken());

        var before = await client.GetFromJsonAsync<JsonElement>("/api/simulation/status", CancellationToken);
        Assert.False(before.GetProperty("isRunning").GetBoolean(), "the store must start empty for this test");

        var start = await client.PostAsync("/api/simulation/start", null, CancellationToken);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);

        using var body = JsonDocument.Parse(await start.Content.ReadAsStringAsync(CancellationToken));
        var created = body.RootElement.GetProperty("population").GetInt32();

        // The acceptance: starting on an empty store yields a POPULATED world, sized by
        // the world's own default (the same resolution POST /api/map/create uses).
        Assert.Equal(WorldPopulation.Default, created);

        // ...and the fresh populated world still starts at tick 0: creating people is
        // content, not elapsed time (t_24c319ad). Read from the start itself, because
        // the simulation loop is already ticking by the time anything else is asked.
        Assert.Equal(0, body.RootElement.GetProperty("tick").GetInt64());

        var world = await client.GetFromJsonAsync<WorldDataStatus>("/api/data", CancellationToken);
        Assert.NotNull(world);
        Assert.True(world!.IsRunning);
        Assert.True(
            world.Genoses.Count >= WorldPopulation.Default,
            $"the served world has {world.Genoses.Count} genoses, expected {WorldPopulation.Default}");

        // The hazard is covered by a signal, not a refusal: a world created WITH its
        // content raises no empty-population warning at all.
        var status = await client.GetFromJsonAsync<JsonElement>("/api/simulation/status", CancellationToken);
        Assert.True(status.GetProperty("isRunning").GetBoolean());
        Assert.True(
            status.GetProperty("emptyPopulationWarnings").GetInt64() == 0,
            $"unexpected empty-population warning: {status.GetProperty("emptyPopulationWarning").GetString()}");
        Assert.Equal(JsonValueKind.Null, status.GetProperty("emptyPopulationWarning").ValueKind);
    }
}
