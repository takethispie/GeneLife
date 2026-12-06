using Arch.Core;
using Genelife.Api.Models;
using Genelife.Api.Services;
using Genelife.Components.Company;
using Genelife.Components.Employment;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Map;
using Genelife.Enums;
using Genelife.Map;
using Genelife.Values;

namespace Genelife.UnitTests.Services;

public class WorldSaveServiceTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Build_PopulatesCompanyFinancialFieldsAndOfficeCount()
    {
        var world = World.Create();
        var index = new EmploymentIndex();

        var account = CompanyAccount.Create(Money.FromUnits(5_000m), 0);
        account.ReservedForPayroll = Money.FromUnits(1_200m);
        account.Arrears = Money.FromUnits(300m);
        account.RevenueLastCycle = Money.FromUnits(9_000m);
        account.WagesLastCycle = Money.FromUnits(6_000m);
        account.State = CompanySolvency.Tight;

        var company = world.Create(
            new CompanyName("Acme"),
            new NetworkId(42),
            account);
        var openOffice = world.Create(new Office("Main", company, 10, Money.FromUnits(100m)));
        world.Create(new Office("Second", company, 5, Money.FromUnits(50m)));
        world.Create(new Office("Closed", company, 5, Money.FromUnits(50m), isClosed: true));

        var employee = world.Create(new Employee(company, openOffice, "Dev", Money.FromUnits(1_000m)));
        index.Add(company, employee);

        var batch = new WorldSaveService().Build(world, index);
        var document = Assert.Single(batch.Companies);

        Assert.Equal((long)42, document.NetworkId);
        Assert.Equal("Acme", document.Name);
        Assert.Equal(1, document.EmployeeCount);
        Assert.Equal(2, document.OfficeCount);
        Assert.Equal(Money.FromUnits(5_000m).Units, document.Balance);
        Assert.Equal(Money.FromUnits(1_200m).Units, document.ReservedForPayroll);
        Assert.Equal(Money.FromUnits(300m).Units, document.Arrears);
        Assert.Equal(Money.FromUnits(9_000m).Units, document.RevenueLastCycle);
        Assert.Equal(Money.FromUnits(6_000m).Units, document.WagesLastCycle);
        Assert.Equal(nameof(CompanySolvency.Tight), document.Solvency);

        var status = document.ToCompanyStatus();
        Assert.Equal((ulong)42, status.NetworkId);
        Assert.Equal("Acme", status.Name);
        Assert.Equal(1, status.EmployeeCount);
        Assert.Equal(2, status.OfficeCount);
        Assert.Equal(Money.FromUnits(5_000m).Units, status.Balance);
        Assert.Equal(Money.FromUnits(1_200m).Units, status.ReservedForPayroll);
        Assert.Equal(Money.FromUnits(300m).Units, status.Arrears);
        Assert.Equal(Money.FromUnits(9_000m).Units, status.RevenueLastCycle);
        Assert.Equal(Money.FromUnits(6_000m).Units, status.WagesLastCycle);
        Assert.Equal(nameof(CompanySolvency.Tight), status.Solvency);
    }

    /// <summary>
    /// Pins the read-model half of the occupancy links and position. The live snapshot path
    /// (<c>SimulationEngine.BuildGenosSnapshots</c>) had these fields while the persisted
    /// <see cref="GenosDocument"/> that actually serves <c>GET /api/genoses</c> did not, so the
    /// endpoint silently served nulls. Both producers must carry them.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Build_PopulatesGenosOccupancyLinksAndPosition()
    {
        var world = World.Create();
        var index = new EmploymentIndex();

        var company = world.Create(new CompanyName("Acme"), new NetworkId(1));
        var office = world.Create(
            new Office("HQ", company),
            new Placement(new TileCoord(10, 10), new Footprint(2, 2), new TileCoord(10, 12), BuildingKind.Office),
            new NetworkId(2));
        var unplacedOffice = world.Create(new Office("Ghost", company), new NetworkId(20));
        var property = world.Create(
            new Property("Block", "Central", Entity.Null, 1),
            new Placement(new TileCoord(20, 20), new Footprint(3, 3), new TileCoord(20, 23), BuildingKind.Residential),
            new NetworkId(3));
        var unit = world.Create(
            new HousingUnit(property, "1A", HousingTier.Basic, 4, Money.FromUnits(500m), isVacant: false),
            new NetworkId(4));

        world.Create(
            new GenName("Employed"),
            new Needs(),
            new CurrentAction(ActionType.Idle, 0f),
            new NetworkId(10),
            new Alive(30),
            new Employee(company, office, "Clerk", 100m),
            new Residence(Entity.Null, unit),
            new Location(12.5f, 34.25f),
            new TilePosition(new TileCoord(7, 8)));

        // Registered but never placed: not a building the client can select, so the id must be null.
        world.Create(
            new GenName("UnplacedWorker"),
            new Needs(),
            new CurrentAction(ActionType.Idle, 0f),
            new NetworkId(11),
            new Alive(30),
            new Employee(company, unplacedOffice, "Clerk", 100m));

        // No Employee and no Residence: unemployed and homeless, so every link stays null.
        world.Create(
            new GenName("Drifter"),
            new Needs(),
            new CurrentAction(ActionType.Idle, 0f),
            new NetworkId(12),
            new Alive(30));

        var batch = new WorldSaveService().Build(world, index);

        var employed = Assert.Single(batch.Genoses, d => d.Name == "Employed");
        Assert.Equal(2L, employed.WorkplaceBuildingNetworkId);
        Assert.Equal("Clerk", employed.JobPosition);
        Assert.Equal(3L, employed.HousingBuildingNetworkId);
        Assert.Equal("1A", employed.HousingUnitNumber);
        Assert.Equal(12.5f, employed.X);
        Assert.Equal(34.25f, employed.Y);
        Assert.Equal(7, employed.TileX);
        Assert.Equal(8, employed.TileY);

        var status = employed.ToGenosStatus();
        Assert.Equal((ulong)2, status.WorkplaceBuildingNetworkId);
        Assert.Equal("Clerk", status.JobPosition);
        Assert.Equal((ulong)3, status.HousingBuildingNetworkId);
        Assert.Equal("1A", status.HousingUnitNumber);
        Assert.Equal(12.5f, status.X);
        Assert.Equal(34.25f, status.Y);
        Assert.Equal(7, status.TileX);
        Assert.Equal(8, status.TileY);

        var unplaced = Assert.Single(batch.Genoses, d => d.Name == "UnplacedWorker").ToGenosStatus();
        Assert.Null(unplaced.WorkplaceBuildingNetworkId);
        Assert.Equal("Clerk", unplaced.JobPosition);

        var drifter = Assert.Single(batch.Genoses, d => d.Name == "Drifter").ToGenosStatus();
        Assert.Null(drifter.WorkplaceBuildingNetworkId);
        Assert.Null(drifter.HousingBuildingNetworkId);
        Assert.Null(drifter.JobPosition);
        Assert.Null(drifter.HousingUnitNumber);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void ToGenosStatus_MapsUnsetOccupancyLinksToNull_NotZero()
    {
        var status = new GenosDocument().ToGenosStatus();

        Assert.Null(status.WorkplaceBuildingNetworkId);
        Assert.Null(status.HousingBuildingNetworkId);
        Assert.Null(status.JobPosition);
        Assert.Null(status.HousingUnitNumber);
    }

    /// <summary>
    /// The periodic save feeds the builder one entity slice per tick; the one-pass
    /// <see cref="WorldSaveService.Build"/> path (shutdown, world creation) feeds it the
    /// whole list. Both must produce the same batch — the sliced path is not allowed to
    /// drop or duplicate a document, and the company office count is a cross-entity
    /// aggregate that must still be complete when the last slice lands.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Sliced_build_matches_the_whole_world_build()
    {
        var world = World.Create();
        var index = new EmploymentIndex();

        var company = world.Create(new CompanyName("Acme"), new NetworkId(1));
        var openOffice = world.Create(new Office("Main", company, 10, Money.FromUnits(100m)), new NetworkId(2));
        world.Create(new Office("Second", company, 5, Money.FromUnits(50m)), new NetworkId(3));
        world.Create(new Office("Closed", company, 5, Money.FromUnits(50m), isClosed: true), new NetworkId(4));

        for (var i = 0; i < 25; i++)
        {
            var employee = world.Create(
                new GenName($"Genos_{i}"),
                new Needs(),
                new CurrentAction(ActionType.Idle, 0f),
                new NetworkId((ulong)(100 + i)),
                new Alive(30));
            if (i % 2 == 0)
            {
                world.Add(employee, new Employee(company, openOffice, "Clerk", Money.FromUnits(1_000m)));
                index.Add(company, employee);
            }
        }

        var service = new WorldSaveService();
        var whole = service.Build(world, index);

        var entities = new List<Entity>();
        var all = new QueryDescription();
        world.Query(in all, (Entity entity) => entities.Add(entity));

        var builder = ((IWorldPersistence)service).BeginBuild(world, index);
        for (var start = 0; start < entities.Count; start += 3)
        {
            var end = Math.Min(entities.Count, start + 3);
            builder.AddEntities(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(entities)[start..end]);
        }
        var sliced = (WorldSaveBatch)builder.Complete();

        Assert.Equal(whole.Genoses.Count, sliced.Genoses.Count);
        Assert.Equal(whole.Companies.Count, sliced.Companies.Count);
        Assert.Equal(25, sliced.Genoses.Count);

        var wholeCompany = Assert.Single(whole.Companies);
        var slicedCompany = Assert.Single(sliced.Companies);
        Assert.Equal(2, slicedCompany.OfficeCount);
        Assert.Equal(wholeCompany.OfficeCount, slicedCompany.OfficeCount);
        Assert.Equal(wholeCompany.EmployeeCount, slicedCompany.EmployeeCount);
        Assert.Equal(13, slicedCompany.EmployeeCount);

        // Same documents, in the same order: the slice boundary must not reorder the batch.
        Assert.Equal(
            whole.Genoses.Select(d => d.NetworkId),
            sliced.Genoses.Select(d => d.NetworkId));
    }
}
