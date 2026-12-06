using Arch.Core;
using Genelife.Api.Repositories;
using Genelife.Api.Services;
using Genelife.Components.Company;
using Genelife.Components.Employment;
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
/// GLF-77: a measured route is not a permitted walk.
///
/// <para><b>What was wrong.</b> Enrolment ordered the employers it could hire into by
/// <c>a.WalkTiles.CompareTo(b.WalkTiles)</c>, and "no route" is stored as <c>-1</c> — so the one
/// employer the player could never reach sorted FIRST, ahead of every real distance. The seat was
/// granted there, the home was the fallback (cheapest vacant unit), and the dial then refused the walk
/// it had just published a target hint for: <c>GoToWork -&gt; out_of_range ("There is no way to walk
/// there.")</c>. Measured on the production world (16,000², 2,500 genoses): 130 postings, **0 routable**
/// from the granted door, and 400 of the world's own home→office pairs also 0 routable — the number
/// #312 quoted (264) was measured on a 60-genos fixture that world does not resemble.</para>
///
/// <para><b>What these tests pin.</b> A seat or a shop is only granted/published when a route really
/// exists from where the life stands; a candidate with no route never outranks one with a route; and on
/// the production extent, whatever the grant publishes is walkable (or the life is honestly unemployed
/// with the numbers on <c>SeatSearch</c>).</para>
/// </summary>
public sealed class PlayerWalkGrantTests
{
    private const long Tick = 200;
    private const string PlayerId = "walk-grant-player";

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void A_seat_with_no_walk_is_not_granted()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var networkIds = new NetworkIdRegistry();
        var map = NewMap(world, WaterRingAround(new TileCoord(30, 30)));

        CreateHome(world, economy, "Home", new TileCoord(10, 10));
        // The only employer sits behind water: entry land, every approach a lake.
        CreateEmployer(world, economy, networkIds, "Walled Co", new TileCoord(30, 30));
        var genos = NewGenos(world, economy, networkIds, new TileCoord(0, 0));

        var result = new PlayerOnboarding(world, economy, networkIds, map).TryOnboard(PlayerId, genos, Tick);

        Assert.NotNull(result);
        // A job the player cannot walk to is the refusal the dial prints later, not a grant.
        Assert.Equal(0UL, result!.OfficeNetworkId);
        Assert.Equal(-1, result.OfficeWalkTiles);
        Assert.False(world.Has<Employee>(genos));
        Assert.False(world.Has<Genelife.Components.Player.PlayerEmployment>(genos));
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void A_candidate_with_no_route_does_not_outrank_a_routable_one()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var networkIds = new NetworkIdRegistry();
        // The water ring is built into the map so BOTH employers are routed by the production pathfinder.
        var map = NewMap(world, WaterRingAround(new TileCoord(30, 30)));

        CreateHome(world, economy, "Home", new TileCoord(10, 10));
        var walled = CreateEmployer(world, economy, networkIds, "Walled Co", new TileCoord(30, 30));
        var reachable = CreateEmployer(world, economy, networkIds, "Near Co", new TileCoord(20, 20));
        var genos = NewGenos(world, economy, networkIds, new TileCoord(0, 0));

        var result = new PlayerOnboarding(world, economy, networkIds, map).TryOnboard(PlayerId, genos, Tick);

        Assert.NotNull(result);
        // Old order: -1 (no route) sorted before 20, so the hire went to the office nobody can walk to.
        Assert.True(world.Has<Employee>(genos));
        Assert.Equal(reachable, world.Get<Employee>(genos).Office);
        Assert.NotEqual(walled, world.Get<Employee>(genos).Office);
        Assert.Equal(20, result!.OfficeWalkTiles);          // home (10,10) -> office (20,20)
        Assert.Equal(NetworkIdOf(world, reachable), result.OfficeNetworkId);
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void A_shop_with_no_walk_is_not_published()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var networkIds = new NetworkIdRegistry();
        var map = NewMap(world, WaterRingAround(new TileCoord(30, 30)));

        CreateHome(world, economy, "Home", new TileCoord(10, 10));
        // A shop nobody can walk to and one they can; no postings, so the seat half stays empty.
        CreateOffice(world, economy, networkIds, "Walled Shop", new TileCoord(30, 30));
        var reachable = CreateOffice(world, economy, networkIds, "Near Shop", new TileCoord(20, 20));
        var genos = NewGenos(world, economy, networkIds, new TileCoord(0, 0));

        var result = new PlayerOnboarding(world, economy, networkIds, map).TryOnboard(PlayerId, genos, Tick);

        Assert.NotNull(result);
        // The old order put WalkTiles = -1 first, so the client was told to buy at a shop it cannot reach.
        Assert.Equal(NetworkIdOf(world, reachable), result!.ShopNetworkId);
        Assert.Equal(20, result.ShopWalkTiles);
    }

    /// <summary>
    /// <b>Scenario</b>, not fast loop: it builds the product world (16,000², 2,500 lives), which is
    /// minutes of CPU since generation became eager (PR #339). It is the one test here that genuinely
    /// asserts product-extent behaviour — the claim is about the ruled world, so shrinking it would
    /// change what it asserts — hence the Scenario tag and the explicit opt-in rather than
    /// <see cref="MapOptions.Scaffold"/>.
    /// </summary>
    [Fact(Timeout = TestTimeouts.Scenario)]
    [Trait("Category", "Scenario")]
    public void On_the_production_extent_a_granted_job_is_walkable_or_the_life_is_honestly_unemployed()
    {
        // The world the loop gate runs on: 16,000² and the ruled default population (2,500 genoses).
        var engine = new SimulationEngine { AllowProductExtent = true };
        engine.MapOptions = MapOptions.Default;
        engine.Initialize();
        engine.GeneratePopulation(Genelife.Api.DTOs.WorldPopulation.Default, Genelife.Api.DTOs.WorldPopulation.DefaultSeed);

        var playerId = "walk-grant-production";
        var genosNetworkId = engine.EnsurePlayerGenos(playerId);
        var life = engine.BuildPlayerLife(playerId);
        Assert.NotNull(life);

        var measured = engine.ExecuteWithWorld(world =>
        {
            Assert.True(engine.NetworkIds.TryGetEntity(new NetworkId(genosNetworkId), out var genos));
            var here = world.Get<TilePosition>(genos).Tile;
            var map = engine.MapContext!.Map;
            if (!world.Has<Employee>(genos))
                return (Employed: false, Route: -1, Office: 0UL, Here: here);

            var office = world.Get<Employee>(genos).Office;
            var entry = world.Get<Placement>(office).Entry;
            var route = WalkCommand.FindRoute(map, here, entry);
            return (Employed: true, Route: route?.Count ?? -1, Office: NetworkIdOf(world, office), Here: here);
        });

        if (measured.Employed)
        {
            // Whatever the grant publishes must be a walk the action path will grant.
            Assert.True(measured.Route >= 0,
                $"granted office {measured.Office} is not walkable from {measured.Here}: the dial would answer out_of_range");
        }
        else
        {
            // No seat is walkable on this world: the surface says so with numbers, never a silent hole.
            Assert.NotNull(life!.Employment.SeatSearch);
            Assert.NotEqual(Genelife.Api.DTOs.SeatSearchOutcomes.Near, life.Employment.SeatSearch!.Outcome);
        }

        engine.Shutdown();
    }

    // ── fixtures (a synthetic all-land 1024x1024 world, so the production pathfinder routes) ─────

    private static MapContext NewMap(World world, HashSet<TileCoord>? water = null)
    {
        var options = new MapOptions { MapId = "walk-grant", Width = 1024, Height = 1024, Seed = 1 };
        var grid = TileGrid.Lazy(
            options.Bounds,
            tile => water is not null && water.Contains(tile) ? TileFlags.Water : TileFlags.Land);
        var generated = new GeneratedMap
        {
            Options = options,
            Tiles = grid,
            Lots = new List<MapLot>(),
            SpawnPoints = new List<TileCoord> { new(0, 0) },
            CanonicalSignature = "walk-grant",
        };
        var map = new WorldMap();
        map.Load(generated, options.Version);
        return new MapContext(world, options, MapGenerationOptions.Default, generated, map);
    }

    private static HashSet<TileCoord> WaterRingAround(TileCoord tile) =>
        new()
        {
            new(tile.X - 1, tile.Y), new(tile.X + 1, tile.Y),
            new(tile.X, tile.Y - 1), new(tile.X, tile.Y + 1),
        };

    private static Entity NewGenos(World world, EconomyContext economy, NetworkIdRegistry networkIds, TileCoord tile)
    {
        var repository = new GenosRepository(world, networkIds, economy, map: null);
        var networkId = repository.Add("Newcomer", 25, PlayerId);
        Assert.True(networkIds.TryGetEntity(networkId, out var genos));
        world.Add(genos, new TilePosition(tile));
        return genos;
    }

    private static Entity CreateHome(World world, EconomyContext economy, string name, TileCoord entry)
    {
        HousingBootstrap.CreateProperty(
            world, economy, "Central", HousingTier.Basic, 1, 0.6f, 0.5f, Tick, name: name);
        var property = PropertyNamed(world, name);
        world.Add(property, new Placement(entry, new Footprint(1, 1), entry, BuildingKind.Residential));
        return property;
    }

    private static Entity CreateEmployer(
        World world, EconomyContext economy, NetworkIdRegistry networkIds, string name, TileCoord entry)
    {
        var office = CreateOffice(world, economy, networkIds, name, entry);
        var company = world.Get<Office>(office).Company;
        new JobPostingRepository(world, networkIds, economy).Open(
            new NetworkId(NetworkIdOf(world, company)), new NetworkId(NetworkIdOf(world, office)),
            "Engineer", Money.FromUnits(900m), Skill.None, seats: 1, Tick);
        return office;
    }

    private static Entity CreateOffice(
        World world, EconomyContext economy, NetworkIdRegistry networkIds, string name, TileCoord entry)
    {
        var company = world.Create(new CompanyName(name));
        var companyId = networkIds.Allocate(company);
        world.Add(company, companyId);
        economy.Accounts.GetOrCreate(company, Money.FromUnits(10_000m), Tick);

        var office = world.Create(new Office($"{name} office", company, capacity: 10));
        var officeId = networkIds.Allocate(office);
        world.Add(office, officeId);
        world.Add(office, new Placement(entry, new Footprint(1, 1), entry, BuildingKind.Office));
        return office;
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
}
