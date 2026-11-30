using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Genelife.Api.Auth;
using Genelife.Api.DTOs;
using Genelife.Map;
using Genelife.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Genelife.UnitTests.Endpoints.Wolverine;

/// <summary>
/// The loud signal that replaced #179's <c>409 no_population</c> (t_2f5f2dff).
/// <para>
/// A world with a map and no people is still SERVED — refusing it was the wrong
/// resolution, and the PO ruled that world creation creates its content instead — but
/// it is never served SILENTLY: the server logs a warning and counts it on
/// <c>GET /api/simulation/status</c> (and <c>GET /api/simulation/metrics</c>), because
/// 0 genoses is indistinguishable from a broken load serving defaults (t_2b5e32dd).
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class EmptyPopulationSignalTests : IClassFixture<TestApplicationFactory>
{
    private readonly TestApplicationFactory factory;
    private readonly JwtTokenService tokenService;

    public EmptyPopulationSignalTests(TestApplicationFactory fixture)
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

    private static async Task StopIfRunningAsync(HttpClient client)
    {
        // 400 "not running" is fine; we only need a known, stopped starting point.
        await client.PostAsync("/api/simulation/stop", null, CancellationToken);
    }

    [Fact]
    public async Task An_explicitly_empty_world_is_served_loudly_never_refused()
    {
        var client = CreateClient(AdminToken());
        await StopIfRunningAsync(client);

        // An admin asking for population 0 is an explicit request for an empty world:
        // it is honoured (200, not 409) — and it is the one case that must shout.
        var created = await client.PostAsJsonAsync(
            "/api/map/create",
            new CreateMapRequest(62, 128, 128, 0, 62, null, null, true),
            CancellationToken);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        var status = await client.GetFromJsonAsync<JsonElement>("/api/simulation/status", CancellationToken);
        Assert.True(status.GetProperty("isRunning").GetBoolean(), "the empty world is served, not refused");
        Assert.True(status.GetProperty("emptyPopulationWarnings").GetInt64() >= 1);
        Assert.False(string.IsNullOrWhiteSpace(status.GetProperty("emptyPopulationWarning").GetString()));

        var world = await client.GetFromJsonAsync<WorldDataStatus>("/api/data", CancellationToken);
        Assert.NotNull(world);
        Assert.Empty(world!.Genoses);
    }

    [Fact]
    public async Task Stopping_and_starting_again_recreates_the_worlds_content()
    {
        var client = CreateClient(AdminToken());
        await StopIfRunningAsync(client);

        // Name the world this test stops and restarts instead of inheriting whatever the
        // previous test left on the shared engine. Left to inherit, it picks up the 128x128
        // empty world above and the start rebuilds 2,500 genoses across 16,384 tiles — a
        // density the product never runs, where PathfindingSystem's periodic pass overruns
        // the tick budget by 200-270ms every ~60 ticks (t_4c60f991). The product extent is
        // read from MapOptions.Default, never restated, so a resize moves it.
        var created = await client.PostAsJsonAsync(
            "/api/map/create",
            new CreateMapRequest(63, MapOptions.Default.Width, MapOptions.Default.Height, 0, 63, null, null, true),
            CancellationToken);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        // create stood the world up; stop it so the start below is the real stop-then-start
        // the test is about, on this world rather than on the shared engine's leftover map.
        await StopIfRunningAsync(client);

        // Starting after a stop rebuilds the world — and a world is its map AND its
        // people, so the rebuilt one is populated (t_2f5f2dff).
        var start = await client.PostAsync("/api/simulation/start", null, CancellationToken);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);

        using var body = JsonDocument.Parse(await start.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal(WorldPopulation.Default, body.RootElement.GetProperty("population").GetInt32());
        Assert.Equal(0, body.RootElement.GetProperty("tick").GetInt64());

        var world = await client.GetFromJsonAsync<WorldDataStatus>("/api/data", CancellationToken);
        Assert.NotNull(world);
        Assert.True(world!.IsRunning);
        Assert.True(world.Genoses.Count >= WorldPopulation.Default);
    }
}
