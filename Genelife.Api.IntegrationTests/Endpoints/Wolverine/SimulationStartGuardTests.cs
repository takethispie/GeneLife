using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Genelife.Api.Auth;
using Genelife.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Genelife.UnitTests.Endpoints.Wolverine;

[Trait("Category", "Integration")]
public sealed class SimulationStartGuardTests : IClassFixture<TestApplicationFactory>
{
    private readonly TestApplicationFactory factory;
    private readonly JwtTokenService tokenService;

    public SimulationStartGuardTests(TestApplicationFactory fixture)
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

    [Fact]
    public async Task Start_on_a_fresh_empty_world_is_refused_and_leaves_it_not_running()
    {
        // A fresh store has no snapshot and no read model, so there is no population
        // to simulate. /start must refuse (t_7a75bd2a) rather than build a map-only
        // world and report isRunning=true.
        var client = CreateClient(AdminToken());

        var start = await client.PostAsync("/api/simulation/start", null, CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, start.StatusCode);

        using var body = JsonDocument.Parse(await start.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal("no_population", body.RootElement.GetProperty("code").GetString());
        Assert.Contains(
            "population",
            body.RootElement.GetProperty("message").GetString(),
            StringComparison.OrdinalIgnoreCase);

        var status = await client.GetFromJsonAsync<JsonElement>("/api/simulation/status", CancellationToken);
        var isRunning = status.GetProperty("isRunning").GetBoolean();
        var genoses = status.GetProperty("genoses").GetArrayLength();

        Assert.False(isRunning, "A refused start must not leave the world running");
        // The reported invariant: status must never pair isRunning=true with genoses=0.
        Assert.False(isRunning && genoses == 0, "status paired isRunning=true with genoses=0");
    }
}
