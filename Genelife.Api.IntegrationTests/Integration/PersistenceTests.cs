using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Genelife.Api.Auth;
using Genelife.Api.Models;
using Genelife.Api.Services;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Genelife.UnitTests.Integration;

[Trait("Category", "Integration")]
public sealed class PersistenceTests : IClassFixture<TestApplicationFactory>
{
    private readonly TestApplicationFactory factory;

    public PersistenceTests(TestApplicationFactory fixture)
    {
        factory = fixture;
    }

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    private static async Task WaitForCommandResultAsync(HttpClient client, Guid commandId)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var response = await client.GetAsync($"/api/commands/{commandId}", CancellationToken);
            if (response.StatusCode == HttpStatusCode.OK)
                return;

            await Task.Delay(25, CancellationToken);
        }

        throw new TimeoutException($"Command {commandId} was not applied in time.");
    }

    [Fact]
    public async Task Simulation_stop_saves_to_marten()
    {
        var engine = factory.Services.GetRequiredService<SimulationEngine>();
        var manager = factory.Services.GetRequiredService<SimulationManager>();
        var saveService = factory.Services.GetRequiredService<WorldSaveService>();
        var store = factory.Services.GetRequiredService<IDocumentStore>();
        var token = factory.Services.GetRequiredService<JwtTokenService>().CreateToken("admin-1", isAdmin: true).Token;

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var start = await client.PostAsync("/api/simulation/start", null, CancellationToken);
        Assert.True(start.IsSuccessStatusCode || start.StatusCode == System.Net.HttpStatusCode.BadRequest);

        var name = $"PersistedGenos_{Guid.NewGuid():N}";
        var add = await client.PostAsJsonAsync(
            "/api/simulation/genoses",
            new { name, age = 31 },
            CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, add.StatusCode);

        // The endpoint returns 202 + a command id; the command is applied on the next tick.
        // Wait for the outcome before snapshotting the world so the genos is present.
        using var addDoc = JsonDocument.Parse(await add.Content.ReadAsStringAsync(CancellationToken));
        var commandId = addDoc.RootElement.GetProperty("commandId").GetGuid();
        await WaitForCommandResultAsync(client, commandId);

        await saveService.SaveAsync(engine.World!, engine.EmploymentIndex!);

        await using var session = store.LightweightSession();
        var docs = await session.Query<GenosDocument>().ToListAsync(CancellationToken);
        Assert.Contains(docs, doc => doc.Name == name);

        var stop = await client.PostAsync("/api/simulation/stop", null, CancellationToken);
        Assert.True(stop.IsSuccessStatusCode || stop.StatusCode == System.Net.HttpStatusCode.BadRequest);

        manager.StopSimulation();
    }

    [Fact]
    public async Task Document_store_is_accessible_from_test()
    {
        var store = factory.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession();

        session.Store(new GenosDocument
        {
            Id = Guid.NewGuid(),
            NetworkId = 999,
            Name = "DirectStore",
            Age = 21,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        await session.SaveChangesAsync(CancellationToken);

        var docs = await session.Query<GenosDocument>().ToListAsync(CancellationToken);
        Assert.Contains(docs, d => d.Name == "DirectStore");
    }
}
