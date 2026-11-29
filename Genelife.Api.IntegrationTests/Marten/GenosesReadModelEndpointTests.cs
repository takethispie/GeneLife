using System.Net.Http.Headers;
using System.Net.Http.Json;
using Arch.Core;
using Genelife.Api.Auth;
using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Genelife.Components.Company;
using Genelife.Components.Employment;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Map;
using Genelife.Enums;
using Genelife.Map;
using Genelife.Values;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Genelife.UnitTests.Marten;

/// <summary>
/// End-to-end proof for the read model that serves <c>GET /api/genoses</c>. The persisted
/// <see cref="Genelife.Api.Models.GenosDocument"/> must carry the occupancy links and position that
/// the live snapshot path already exposes, otherwise the endpoint serves nulls (and tile 0,0) for
/// every genos while <c>SimulationEngine.BuildGenosSnapshots</c> stays correct.
/// </summary>
[Trait("Category", "Integration")]
public sealed class GenosesReadModelEndpointTests : IClassFixture<TestApplicationFactory>
{
    private readonly TestApplicationFactory factory;

    public GenosesReadModelEndpointTests(TestApplicationFactory fixture) => factory = fixture;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task GetAllGenoses_serves_occupancy_links_and_position_from_the_read_model()
    {
        var saveService = factory.Services.GetRequiredService<WorldSaveService>();
        var token = factory.Services.GetRequiredService<JwtTokenService>()
            .CreateToken("admin-1", isAdmin: true).Token;

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var employedName = $"Housed_{suffix}";
        var unplacedName = $"Unplaced_{suffix}";
        var drifterName = $"Drifter_{suffix}";

        var world = World.Create();
        var company = world.Create(new CompanyName("Acme"), new NetworkId(9001));
        var office = world.Create(
            new Office("HQ", company),
            new Placement(new TileCoord(10, 10), new Footprint(2, 2), new TileCoord(10, 12), BuildingKind.Office),
            new NetworkId(9002));
        var unplacedOffice = world.Create(new Office("Ghost", company), new NetworkId(9003));
        var property = world.Create(
            new Property("Block", "Central", Entity.Null, 1),
            new Placement(new TileCoord(20, 20), new Footprint(3, 3), new TileCoord(20, 23), BuildingKind.Residential),
            new NetworkId(9004));
        var unit = world.Create(
            new HousingUnit(property, "1A", HousingTier.Basic, 4, Money.FromUnits(500m), isVacant: false),
            new NetworkId(9005));

        world.Create(
            new GenName(employedName), new Needs(), new CurrentAction(ActionType.Idle, 0f),
            new NetworkId(9101), new Alive(30), new Employee(company, office, "Clerk", 100m),
            new Residence(Entity.Null, unit), new Location(12.5f, 34.25f), new TilePosition(new TileCoord(7, 8)));

        // Registered but never placed: the building is not selectable, so the link must be null.
        world.Create(
            new GenName(unplacedName), new Needs(), new CurrentAction(ActionType.Idle, 0f),
            new NetworkId(9102), new Alive(30), new Employee(company, unplacedOffice, "Clerk", 100m));

        // Unemployed and homeless: every link stays null.
        world.Create(
            new GenName(drifterName), new Needs(), new CurrentAction(ActionType.Idle, 0f),
            new NetworkId(9103), new Alive(30));

        await saveService.SaveBatchAsync(saveService.Build(world, new EmploymentIndex()));

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var statuses = await client.GetFromJsonAsync<List<GenosStatus>>("/api/genoses", CancellationToken);
        Assert.NotNull(statuses);

        var employed = statuses!.Single(s => s.Name == employedName);
        Assert.Equal((ulong)9002, employed.WorkplaceBuildingNetworkId);
        Assert.Equal("Clerk", employed.JobPosition);
        Assert.Equal((ulong)9004, employed.HousingBuildingNetworkId);
        Assert.Equal("1A", employed.HousingUnitNumber);
        Assert.Equal(12.5f, employed.X);
        Assert.Equal(34.25f, employed.Y);
        Assert.Equal(7, employed.TileX);
        Assert.Equal(8, employed.TileY);

        var unplaced = statuses.Single(s => s.Name == unplacedName);
        Assert.Null(unplaced.WorkplaceBuildingNetworkId);
        Assert.Equal("Clerk", unplaced.JobPosition);

        var drifter = statuses.Single(s => s.Name == drifterName);
        Assert.Null(drifter.WorkplaceBuildingNetworkId);
        Assert.Null(drifter.HousingBuildingNetworkId);
        Assert.Null(drifter.JobPosition);
        Assert.Null(drifter.HousingUnitNumber);
    }
}
