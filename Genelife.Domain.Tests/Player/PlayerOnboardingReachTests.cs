using Arch.Core;
using Genelife.Api.Repositories;
using Genelife.Api.Services;
using Genelife.Components.Company;
using Genelife.Components.Consumption;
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
/// GLF-73: a first life BEGINS WHERE IT LIVES. The genos stands at the door of the home the grant
/// assigned, and the two walks a first session really takes — to the seat and to a shop — must each be
/// within <see cref="PlayerOnboarding.WalkBudgetTiles"/> (512 routed tiles) <b>from that door</b>, not
/// from the tile the life was minted on (~5,100 Manhattan away in the live world).
///
/// <para>These tests use a real <see cref="WorldMap"/> — a synthetic all-land 1024x1024 grid, so routing
/// is the production <see cref="TilePathfinder"/> — and every number asserted is a routed tile count,
/// never a straight line. The product-extent numbers are in the PR, measured on a generated 16,000²
/// world; the extent here is chosen so the numbers are stable.</para>
/// </summary>
public sealed class PlayerOnboardingReachTests
{
    private const long Tick = 200;
    private const string PlayerId = "reach-player";

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_first_life_stands_at_its_granted_homes_door()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var networkIds = new NetworkIdRegistry();
        var map = NewMap(world);

        var home = CreateHome(world, economy, "Home", new TileCoord(10, 10), neighbourhood: 0.5f);
        var genos = NewGenos(world, economy, networkIds, new TileCoord(0, 0));

        var result = new PlayerOnboarding(world, economy, networkIds, map).TryOnboard(PlayerId, genos, Tick);

        Assert.NotNull(result);
        Assert.Equal(home, UnitPropertyOf(world, genos));
        // The walk a session starts with is zero: the life is AT the door, not 20 tiles from it.
        Assert.Equal(new TileCoord(10, 10), world.Get<TilePosition>(genos).Tile);
        Assert.Equal(0, result!.UnitWalkTiles);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_home_is_chosen_so_the_seat_and_a_shop_are_both_within_the_walk_budget()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var networkIds = new NetworkIdRegistry();
        var map = NewMap(world);

        // The policy order alone would grant the FAR one: same rent, much better neighbourhood.
        var far = CreateHome(world, economy, "Far", new TileCoord(500, 500), neighbourhood: 0.9f);
        var near = CreateHome(world, economy, "Near", new TileCoord(10, 10), neighbourhood: 0.2f);
        Assert.True(far != near);

        // …but only the near one has an employer (and so a shop) at its door.
        var employer = CreateEmployer(world, economy, networkIds, "Near Co", new TileCoord(20, 20));
        var genos = NewGenos(world, economy, networkIds, new TileCoord(0, 0));

        var result = new PlayerOnboarding(world, economy, networkIds, map).TryOnboard(PlayerId, genos, Tick);

        Assert.NotNull(result);
        Assert.Equal(near, UnitPropertyOf(world, genos));
        Assert.Equal(new TileCoord(10, 10), world.Get<TilePosition>(genos).Tile);
        Assert.Equal(0, result!.UnitWalkTiles);                        // standing at the home's door
        Assert.Equal(20, result.OfficeWalkTiles);                      // (10,10) -> (20,20), routed
        Assert.Equal(20, result.ShopWalkTiles);                        // the grocer is an office here
        Assert.Equal(NetworkIdOf(world, employer), result.ShopNetworkId);
        Assert.True(result.OfficeWalkTiles <= PlayerOnboarding.WalkBudgetTiles);
        Assert.True(result.ShopWalkTiles <= PlayerOnboarding.WalkBudgetTiles);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_seat_and_the_shop_are_measured_from_the_home_not_from_the_mint_tile()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var networkIds = new NetworkIdRegistry();
        var map = NewMap(world);

        // A home 400 routed tiles from the mint tile, with the employer right beside the home. From the
        // mint tile the office would be 420 tiles away; from the home's door it is 10. Rows 2 and 3 are
        // the walks a session takes, so the number published must be the second one.
        CreateHome(world, economy, "Home", new TileCoord(200, 200), neighbourhood: 0.5f);
        CreateEmployer(world, economy, networkIds, "Next Door", new TileCoord(210, 200));
        var genos = NewGenos(world, economy, networkIds, new TileCoord(0, 0));

        var result = new PlayerOnboarding(world, economy, networkIds, map).TryOnboard(PlayerId, genos, Tick);

        Assert.NotNull(result);
        Assert.Equal(0, result!.UnitWalkTiles);
        Assert.Equal(10, result.OfficeWalkTiles);
        Assert.Equal(10, result.ShopWalkTiles);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_home_whose_door_cannot_be_stood_on_is_still_granted_and_its_walk_is_stated()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var networkIds = new NetworkIdRegistry();
        var map = NewMap(world, water: new HashSet<TileCoord> { new(10, 10) });

        var home = CreateHome(world, economy, "Home", new TileCoord(10, 10), neighbourhood: 0.5f);
        var genos = NewGenos(world, economy, networkIds, new TileCoord(0, 0));

        var result = new PlayerOnboarding(world, economy, networkIds, map).TryOnboard(PlayerId, genos, Tick);

        Assert.NotNull(result);
        Assert.Equal(home, UnitPropertyOf(world, genos));               // the grant still happens
        Assert.Equal(new TileCoord(0, 0), world.Get<TilePosition>(genos).Tile);   // never teleported into water
        Assert.Equal(-1, result!.UnitWalkTiles);                        // and there is no walk to that door
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_stocked_shop_beats_an_emptied_one_that_is_nearer()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var networkIds = new NetworkIdRegistry();
        var map = NewMap(world);

        CreateHome(world, economy, "Home", new TileCoord(100, 100), neighbourhood: 0.5f);
        var near = CreateEmployer(world, economy, networkIds, "Near", new TileCoord(105, 100));
        var far = CreateEmployer(world, economy, networkIds, "Far", new TileCoord(120, 100));

        // The near store has been emptied (its rows carry no stock); the far one has food on the shelf.
        // A fresh world has NO inventory rows at all, and that is not "unstocked" — see ShopCandidates.
        AddShelf(world, near, stock: 0);
        AddShelf(world, far, stock: 5);

        var genos = NewGenos(world, economy, networkIds, new TileCoord(0, 0));

        var result = new PlayerOnboarding(world, economy, networkIds, map).TryOnboard(PlayerId, genos, Tick);

        Assert.NotNull(result);
        Assert.Equal(NetworkIdOf(world, far), result!.ShopNetworkId);
        Assert.Equal(20, result.ShopWalkTiles);                        // (100,100) -> (120,100)
        // The SEAT is unaffected: it is the nearest employer that can hire, which is the near one.
        Assert.Equal(NetworkIdOf(world, near), result.OfficeNetworkId);
        Assert.Equal(5, result.OfficeWalkTiles);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_world_with_no_shop_and_no_employer_says_so_in_numbers_not_prose()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var networkIds = new NetworkIdRegistry();
        var map = NewMap(world);

        CreateHome(world, economy, "Home", new TileCoord(10, 10), neighbourhood: 0.5f);
        var genos = NewGenos(world, economy, networkIds, new TileCoord(0, 0));

        var result = new PlayerOnboarding(world, economy, networkIds, map).TryOnboard(PlayerId, genos, Tick);

        Assert.NotNull(result);
        Assert.Equal(new TileCoord(10, 10), world.Get<TilePosition>(genos).Tile);   // the home is real
        Assert.Equal(0, result!.UnitWalkTiles);
        Assert.Equal(0UL, result.ShopNetworkId);
        Assert.Equal(-1, result.ShopWalkTiles);
        Assert.Equal(0UL, result.OfficeNetworkId);
        Assert.Equal(-1, result.OfficeWalkTiles);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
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

    [Fact(Timeout = TestTimeouts.FastLoop)]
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

    private static MapContext NewMap(World world, HashSet<TileCoord>? water = null)
    {
        var options = new MapOptions { MapId = "reach-test", Width = 1024, Height = 1024, Seed = 1 };
        var grid = TileGrid.Lazy(
            options.Bounds,
            tile => water is not null && water.Contains(tile) ? TileFlags.Water : TileFlags.Land);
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

    /// <summary>One grocery shelf row for a store, with the given stock — the world's own storage shape.</summary>
    private static void AddShelf(World world, Entity store, int stock)
    {
        world.Create(
            new StoreInventory { ItemIndex = 0, Stock = stock, CurrentPrice = Money.FromUnits(3m), LastRestockTick = Tick },
            new StoreStockLink { Store = store });
    }

    private static ulong NetworkIdOf(World world, Entity entity) =>
        world.Has<NetworkId>(entity) ? world.Get<NetworkId>(entity).Value : 0UL;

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
