using Arch.Core;
using Genelife.Api.Repositories;
using Genelife.Api.Services;
using Genelife.Components.Company;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Map;
using Genelife.Enums;
using Genelife.Economy;
using Genelife.Housing;
using Genelife.Map;
using Genelife.Values;

namespace Genelife.UnitTests.Players;

/// <summary>
/// GLF-61's placement clause: the granted home (and seat) must be one the player can WALK to from
/// their spawn tile, not merely one the grant can carry. These tests use a real
/// <see cref="WorldMap"/> — a synthetic all-land 1024x1024 grid, so routing is the production
/// <see cref="TilePathfinder"/> — and the numbers are the routed tile counts, not straight lines.
/// </summary>
public sealed class PlayerOnboardingReachTests
{
    private const long Tick = 200;
    private const string PlayerId = "reach-player";

    [Fact]
    public void A_reachable_home_beats_a_nearer_to_policy_one()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var networkIds = new NetworkIdRegistry();
        var map = NewMap(world);
        var topLeft = new TileCoord(0, 0);

        // The policy order would pick the FAR one: same rent, but a better neighbourhood.
        var far = CreateHome(world, economy, "Far", new TileCoord(500, 500), neighbourhood: 0.9f);
        var near = CreateHome(world, economy, "Near", new TileCoord(10, 10), neighbourhood: 0.2f);
        Assert.True(far != near);

        var genos = NewGenos(world, economy, networkIds, topLeft);

        var result = new PlayerOnboarding(world, economy, networkIds, map).TryOnboard(PlayerId, genos, Tick);

        Assert.NotNull(result);
        Assert.Equal(UnitPropertyOf(world, genos), near);
        Assert.Equal(20, result!.UnitWalkTiles);                       // 10 + 10, routed
        Assert.True(result.UnitWalkTiles <= PlayerOnboarding.WalkBudgetTiles);
    }

    [Fact]
    public void When_nothing_is_reachable_the_home_is_granted_anyway_and_the_distance_is_stated()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var networkIds = new NetworkIdRegistry();
        var map = NewMap(world);

        var far = CreateHome(world, economy, "Far", new TileCoord(500, 500), neighbourhood: 0.9f);
        var genos = NewGenos(world, economy, networkIds, new TileCoord(0, 0));

        var result = new PlayerOnboarding(world, economy, networkIds, map).TryOnboard(PlayerId, genos, Tick);

        Assert.NotNull(result);
        Assert.Equal(far, UnitPropertyOf(world, genos));               // the grant still happens
        // The far home is granted and the walk is STATED: 1,000 routed tiles from (0,0) to (500,500),
        // far above the 512-tile budget, so the slice's row 1 cannot do it in one span. (Before GLF-71
        // the same walk was -1: the pathfinder could not route it at all. The number is what the
        // placement clause asks for either way.)
        Assert.Equal(1_000, result!.UnitWalkTiles);
        Assert.True(result.UnitWalkTiles > PlayerOnboarding.WalkBudgetTiles);
    }

    [Fact]
    public void The_seat_is_the_nearest_office_the_player_can_walk_to()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var networkIds = new NetworkIdRegistry();
        var map = NewMap(world);

        var farOffice = CreateEmployer(world, economy, networkIds, "Far Co", new TileCoord(400, 400));
        var nearOffice = CreateEmployer(world, economy, networkIds, "Near Co", new TileCoord(5, 5));
        var genos = NewGenos(world, economy, networkIds, new TileCoord(0, 0));

        var result = new PlayerOnboarding(world, economy, networkIds, map).TryOnboard(PlayerId, genos, Tick);

        Assert.NotNull(result);
        Assert.True(world.Has<Genelife.Components.Employment.Employee>(genos));
        Assert.Equal(nearOffice, world.Get<Genelife.Components.Employment.Employee>(genos).Office);
        Assert.NotEqual(farOffice, world.Get<Genelife.Components.Employment.Employee>(genos).Office);
        Assert.Equal(10, result!.OfficeWalkTiles);
        Assert.True(result.OfficeWalkTiles <= PlayerOnboarding.WalkBudgetTiles);
    }

    [Fact]
    public void This_worlds_own_numbers_are_what_the_bound_is_set_against()
    {
        // The two numbers the budget sits between, quoted from the code the walk really runs on.
        Assert.Equal(4096, MovementOptions.Default.MaxPathLength);
        Assert.Equal(512, PlayerOnboarding.WalkBudgetTiles);
        Assert.Equal(4f, MovementOptions.Default.PlayerSpeedTilesPerSecond);
        // and the walk the budget allows fits in a day: 9,600 ticks at 20 ticks/s = 480 s real.
        var walkSeconds = PlayerOnboarding.WalkBudgetTiles / MovementOptions.Default.PlayerSpeedTilesPerSecond;
        Assert.Equal(128f, walkSeconds);
        Assert.True(walkSeconds <= 480f);
    }

    // ── a synthetic world: all-land 1024x1024, so TilePathfinder routes for real ─────────────

    private static MapContext NewMap(World world)
    {
        var options = new MapOptions { MapId = "reach-test", Width = 1024, Height = 1024, Seed = 1 };
        var grid = TileGrid.Lazy(options.Bounds, _ => TileFlags.Land);
        var generated = new GeneratedMap
        {
            Options = options,
            Tiles = grid,
            Lots = new List<MapLot>(),
            SpawnPoints = new List<TileCoord> { new(0, 0) },
            CanonicalSignature = "reach-test",
        };
        var map = new WorldMap();
        map.Load(generated, options.Version);
        return new MapContext(world, options, MapGenerationOptions.Default, generated, map);
    }

    private static Entity NewGenos(World world, EconomyContext economy, NetworkIdRegistry networkIds, TileCoord tile)
    {
        var repository = new GenosRepository(world, networkIds, economy, map: null);
        var networkId = repository.Add("Newcomer", 25, PlayerId);
        Assert.True(networkIds.TryGetEntity(networkId, out var genos));
        world.Add(genos, new TilePosition(tile));
        return genos;
    }

    private static Entity CreateHome(World world, EconomyContext economy, string name, TileCoord entry, float neighbourhood)
    {
        // A property with one vacant unit; the placement is the test's (no lots exist on this map, so
        // the bootstrap placer is not used) and its entry is what a walk ends at.
        HousingBootstrap.CreateProperty(world, economy, "Central", HousingTier.Basic, 1, 0.6f, neighbourhood, Tick, name: name);
        var property = PropertyNamed(world, name);
        world.Add(property, new Placement(entry, new Footprint(1, 1), entry, BuildingKind.Residential));
        return property;
    }

    private static Entity CreateEmployer(World world, EconomyContext economy, NetworkIdRegistry networkIds, string name, TileCoord entry)
    {
        var company = world.Create(new CompanyName(name));
        var companyId = networkIds.Allocate(company);
        world.Add(company, companyId);
        economy.Accounts.GetOrCreate(company, Money.FromUnits(10_000m), Tick);

        var office = world.Create(new Office($"{name} office", company, capacity: 10));
        var officeId = networkIds.Allocate(office);
        world.Add(office, officeId);
        world.Add(office, new Placement(entry, new Footprint(1, 1), entry, BuildingKind.Office));

        new JobPostingRepository(world, networkIds, economy).Open(
            companyId, officeId, "Engineer", Money.FromUnits(900m), Skill.None, seats: 1, Tick);
        return office;
    }

    private static Entity PropertyNamed(World world, string name)
    {
        var found = Entity.Null;
        world.Query(in new QueryDescription().WithAll<Genelife.Components.Housing.Property>(),
            (Entity entity, ref Genelife.Components.Housing.Property property) =>
            {
                if (found == Entity.Null && property.Name == name) found = entity;
            });
        Assert.NotEqual(Entity.Null, found);
        return found;
    }

    private static Entity UnitPropertyOf(World world, Entity genos)
    {
        Assert.True(world.Has<Genelife.Components.Housing.HouseholdMember>(genos));
        var household = world.Get<Genelife.Components.Housing.HouseholdMember>(genos).Household;
        var unit = world.Get<Genelife.Components.Housing.Household>(household).Unit;
        Assert.NotEqual(Entity.Null, unit);
        return world.Get<Genelife.Components.Housing.HousingUnit>(unit).Property;
    }
}
