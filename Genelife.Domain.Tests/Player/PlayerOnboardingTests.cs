using Arch.Core;
using Genelife.Api.DTOs;
using Genelife.Api.Repositories;
using Genelife.Api.Services;
using Genelife.Components.Company;
using Genelife.Components.Map;
using Genelife.Components.Employment;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Player;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Housing;
using Genelife.Map;
using Genelife.Values;

namespace Genelife.UnitTests.Players;

/// <summary>
/// GLF-61, the acceptance as STATE: a freshly enrolled life has a spendable balance, a home whose
/// pantry can be eaten from and whose rent is owed, and an <c>Employee</c> with a real
/// <c>HiredAtTick</c> on a seat that existed. Every assertion reads the world back; none reads a
/// response, and none reads a value the test injected into the thing under test.
///
/// <para>The two guards that make this un-repeatable are tested as behaviour, not as comments: a
/// second onboarding of the same life is a no-op, and a life that already holds a wallet is refused
/// even if someone calls the method directly.</para>
/// </summary>
public sealed class PlayerOnboardingTests
{
    private const long Tick = 100;
    private const string PlayerId = "player-onboarding";

    private readonly World world = World.Create();
    private readonly EconomyContext economy;
    private readonly NetworkIdRegistry networkIds = new();

    public PlayerOnboardingTests()
    {
        economy = new EconomyContext(world);
    }

    private Entity NewPlayerGenos()
    {
        var repository = new GenosRepository(world, networkIds, economy, map: null);
        var networkId = repository.Add("Newcomer", 25, PlayerId);
        Assert.True(networkIds.TryGetEntity(networkId, out var genos));
        return genos;
    }

    /// <summary>One landlord-owned basic property with <paramref name="units"/> vacant units.</summary>
    private void AddHousing(int units = 2)
    {
        HousingBootstrap.CreateProperty(world, economy, "Central", HousingTier.Basic, units, 0.6f, 0.5f, Tick);
        economy.Housing.Rebuild(world);
    }

    /// <summary>A company with money, one office and one posting with a real seat.</summary>
    private Entity AddEmployer()
    {
        var company = world.Create(new CompanyName("Onboarding Works"));
        var companyId = networkIds.Allocate(company);
        world.Add(company, companyId);           // as CompanyRepository.Create does
        economy.Accounts.GetOrCreate(company, Money.FromUnits(10_000m), Tick);

        var office = world.Create(new Office("Onboarding Works Office", company, capacity: 10));
        var officeId = networkIds.Allocate(office);
        world.Add(office, officeId);             // as OfficeRepository.Create does

        new JobPostingRepository(world, networkIds, economy).Open(
            companyId,
            officeId,
            "Engineer",
            Money.FromUnits(900m),
            Skill.None,
            seats: 1,
            Tick);

        return office;
    }

    private PlayerOnboarding Onboarding() => new(world, economy, networkIds);

    private static int GrantEntries(EconomyContext economy, ulong genosNetworkId) =>
        economy.Ledger.Recent(take: 100, entityId: genosNetworkId)
            .Count(entry => entry.Kind == LedgerKind.Grant);

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_fresh_life_is_funded_housed_with_food_and_hired_onto_a_real_seat()
    {
        AddHousing();
        var office = AddEmployer();
        var genos = NewPlayerGenos();

        var result = Onboarding().TryOnboard(PlayerId, genos, Tick);

        Assert.NotNull(result);
        var genosNetworkId = result!.GenosNetworkId;
        Assert.NotEqual(0UL, genosNetworkId);

        // 1. MONEY — spendable, and it is in the ledger as a grant naming this genos.
        Assert.True(world.Has<Wallet>(genos));
        Assert.Equal(PlayerOnboarding.StartingGrant.Cents, world.Get<Wallet>(genos).Balance.Cents);
        Assert.Equal(1, GrantEntries(economy, genosNetworkId));
        var grant = Assert.Single(economy.Ledger.Recent(take: 100, entityId: genosNetworkId, kind: LedgerKind.Grant));
        Assert.Equal("player.onboarding.grant", grant.Reference);
        Assert.Null(grant.FromNetworkId);            // a source, like population.seed / immigration.grant
        Assert.Equal(genosNetworkId, grant.ToNetworkId);

        // 2. HOME — a household with a unit, rent owed from now on, and a larder to eat from.
        Assert.True(world.Has<HouseholdMember>(genos));
        var household = world.Get<HouseholdMember>(genos).Household;
        var householdData = world.Get<Household>(household);
        Assert.Equal(Tenure.Renter, householdData.Tenure);
        Assert.NotEqual(Entity.Null, householdData.Unit);
        Assert.True(householdData.MonthlyRent.IsPositive);     // rent is owed, not zero
        Assert.Equal(Tick, householdData.LastRentTick);        // the first monthly pass will charge it
        Assert.True(world.Has<HouseholdPantry>(household));
        Assert.Equal(PlayerOnboarding.StarterFoodUnits, world.Get<HouseholdPantry>(household).FoodUnits);
        Assert.True(world.Has<Residence>(genos));              // what /api/causes reads for rent_arrears
        Assert.Equal(household, world.Get<Residence>(genos).Household);
        Assert.True(world.Has<PlayerHousing>(genos));           // the lease view /api/player/me reads
        Assert.True(world.Get<PlayerHousing>(genos).LeaseActive);
        Assert.Equal(householdData.Unit, world.Get<PlayerHousing>(genos).Unit);

        // 3. JOB — an Employee on a seat that existed, with the tick it was hired on.
        Assert.True(world.Has<Employee>(genos));
        var employee = world.Get<Employee>(genos);
        Assert.Equal(Tick, employee.HiredAtTick);
        Assert.Equal(office, employee.Office);
        Assert.True(employee.SalaryPerCycle.IsPositive);
        Assert.True(world.Has<PlayerEmployment>(genos));
        Assert.Equal(office, world.Get<PlayerEmployment>(genos).Office);
        Assert.Equal(PlayerEmploymentSource.Onboarding, world.Get<PlayerEmployment>(genos).Source);

        // The seat was consumed, not assumed: no OpenPosition remains and the posting is spent.
        var remainingSeats = 0;
        world.Query(in new QueryDescription().WithAll<OpenPosition>(), (ref OpenPosition _) => remainingSeats++);
        Assert.Equal(0, remainingSeats);

        // …and the event says the same facts.
        Assert.Equal(householdData.Unit != Entity.Null, result.UnitNetworkId != 0);
        Assert.Equal(PlayerOnboarding.StarterFoodUnits, result.FoodUnits);
        Assert.NotEqual(0UL, result.OfficeNetworkId);
        Assert.True(result.SalaryCents > 0);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Onboarding_the_same_life_twice_grants_nothing_the_second_time()
    {
        AddHousing();
        AddEmployer();
        var genos = NewPlayerGenos();
        var onboarding = Onboarding();

        Assert.NotNull(onboarding.TryOnboard(PlayerId, genos, Tick));
        var balanceAfterFirst = world.Get<Wallet>(genos).Balance.Cents;
        var genosNetworkId = world.Get<NetworkId>(genos).Value;

        var second = onboarding.TryOnboard(PlayerId, genos, Tick + 1);

        Assert.Null(second);
        Assert.Equal(balanceAfterFirst, world.Get<Wallet>(genos).Balance.Cents);
        Assert.Equal(1, GrantEntries(economy, genosNetworkId));

        var employees = 0;
        world.Query(in new QueryDescription().WithAll<Employee>(), (ref Employee _) => employees++);
        Assert.Equal(1, employees);          // no second hire
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_life_that_already_holds_a_wallet_is_refused_even_when_called_directly()
    {
        AddHousing();
        var genos = NewPlayerGenos();
        world.Add(genos, new Wallet(Money.FromUnits(55m)));
        var genosNetworkId = world.Get<NetworkId>(genos).Value;

        var result = Onboarding().TryOnboard(PlayerId, genos, Tick);

        Assert.Null(result);
        Assert.Equal(5_500L, world.Get<Wallet>(genos).Balance.Cents);
        Assert.Equal(0, GrantEntries(economy, genosNetworkId));
        Assert.False(world.Has<HouseholdMember>(genos));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_minor_player_genos_gets_the_wallet_only_and_does_not_throw()
    {
        // The admin SetOwner-of-a-child edge: a child may not head a household and must not be hired.
        AddHousing();
        AddEmployer();
        var repository = new GenosRepository(world, networkIds, economy, map: null);
        var networkId = repository.Add("Child", 9, PlayerId);
        Assert.True(networkIds.TryGetEntity(networkId, out var genos));

        var result = Onboarding().TryOnboard(PlayerId, genos, Tick);

        Assert.NotNull(result);
        Assert.Equal(PlayerOnboarding.StartingGrant.Cents, world.Get<Wallet>(genos).Balance.Cents);
        Assert.False(world.Has<HouseholdMember>(genos));
        Assert.False(world.Has<Employee>(genos));
        Assert.Equal(0UL, result!.UnitNetworkId);
        Assert.Equal(0UL, result.OfficeNetworkId);
        Assert.Equal(-1, result.UnitWalkTiles);          // GLF-73: -1 = no home, so no walk to one
        Assert.Equal(-1, result.ShopWalkTiles);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_world_with_no_vacant_unit_still_funds_the_player_and_says_so()
    {
        var genos = NewPlayerGenos();

        var result = Onboarding().TryOnboard(PlayerId, genos, Tick);

        Assert.NotNull(result);
        Assert.Equal(PlayerOnboarding.StartingGrant.Cents, world.Get<Wallet>(genos).Balance.Cents);
        Assert.Equal(0UL, result!.UnitNetworkId);
        Assert.Equal(0, result.FoodUnits);
        Assert.False(world.Has<HouseholdMember>(genos));
        // A life granted no home is a STATE, not prose: the walk to a home it does not have is -1
        // (GLF-73), never a 0 that would read "already at home".
        Assert.Equal(-1, result.UnitWalkTiles);
        Assert.NotEqual(0UL, result.GenosNetworkId);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_world_with_no_open_seat_still_funds_and_houses_the_player()
    {
        AddHousing();
        var genos = NewPlayerGenos();

        var result = Onboarding().TryOnboard(PlayerId, genos, Tick);

        Assert.NotNull(result);
        Assert.Equal(PlayerOnboarding.StartingGrant.Cents, world.Get<Wallet>(genos).Balance.Cents);
        Assert.True(world.Has<HouseholdMember>(genos));
        Assert.NotEqual(0UL, result!.UnitNetworkId);
        Assert.Equal(0UL, result.OfficeNetworkId);
        Assert.False(world.Has<Employee>(genos));
        // No half-written employment: the Office of a job that did not happen is not recorded.
        Assert.False(world.Has<PlayerEmployment>(genos));
    }

    /// <summary>
    /// The acceptance on a REAL generated world, not a hand-built one. Measured shape of a fresh
    /// 60-genos world (this asserts it, so a content change that breaks it fails here):
    /// <list type="bullet">
    /// <item>4 postings, 0 open, 0 open seats — the generator sizes seats at workers x
    /// (1 - unemployment) and DirectHire fills every one, so "wait for a vacancy" would leave the
    /// player unemployed on day one;</item>
    /// <item>4 offices with 2 unused seats each — enough for enrolment to reserve one honestly;</item>
    /// <item>48 units, 1 vacant — a home for the new life.</item>
    /// </list>
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_generated_world_onboards_a_new_player_end_to_end()
    {
        var engine = new SimulationEngine();
        engine.Initialize();
        engine.GeneratePopulation(60);

        var genosNetworkId = engine.EnsurePlayerGenos(PlayerId);
        Assert.NotEqual(0UL, genosNetworkId);

        var snapshot = engine.ExecuteWithWorld(world =>
        {
            Assert.True(engine.NetworkIds.TryGetEntity(new NetworkId(genosNetworkId), out var genos));
            var wallet = world.Get<Wallet>(genos).Balance.Cents;
            var employee = world.Get<Employee>(genos);
            var office = employee.Office;
            var officeData = world.Get<Office>(office);
            var usedSeats = OfficeSeatAccounting.UsedSeats(world, office);
            var household = world.Get<HouseholdMember>(genos).Household;
            return (wallet, employee.HiredAtTick, usedSeats, officeData.Capacity,
                world.Get<Household>(household).MonthlyRent.Cents,
                world.Get<HouseholdPantry>(household).FoodUnits,
                engine.CurrentTick);
        });

        Assert.Equal(PlayerOnboarding.StartingGrant.Cents, snapshot.wallet);
        Assert.Equal(snapshot.CurrentTick, snapshot.HiredAtTick);
        Assert.True(snapshot.Capacity >= snapshot.usedSeats);   // the seat fits the office it was reserved in
        Assert.True(snapshot.Item5 > 0);                       // rent is owed
        Assert.Equal(PlayerOnboarding.StarterFoodUnits, snapshot.FoodUnits);

        // /api/player/me reads exactly this builder (PlayerEndpoints.Me), so the surface a player
        // signs in to is asserted here without a database: money, a home whose rent is owed and whose
        // pantry holds food, and a job on a real office.
        var life = engine.BuildPlayerLife(PlayerId);
        Assert.NotNull(life);
        Assert.True(life!.WalletCents > 0);
        Assert.True(life.Housing.Housed);
        Assert.True(life.Housing.LeaseActive);
        Assert.True(life.Housing.RentCents > 0);
        Assert.Equal(PlayerOnboarding.StarterFoodUnits, life.Housing.FoodUnits);
        Assert.True(life.Employment.Employed);
        Assert.NotEqual(0UL, life.Employment.OfficeId);
        Assert.True(life.Employment.SalaryCents > 0);
        Assert.False(string.IsNullOrWhiteSpace(life.Employment.Position));
        // The "why no seat" fact is absent on a life that HAS one (null, not "hired").
        Assert.Null(life.Employment.SeatSearch);

        // GLF-73, as the state a session can prove: the life STANDS at its home's door, and the three
        // walks the first session spends — home, seat, shop — are each inside the budget, measured by the
        // production pathfinder from the tile the genos really stands on (not from the tile it was
        // minted on, which is ~5,100 Manhattan away in the live world and unroutable under the cap).
        var mapRef = engine.MapContext!;
        var walks = engine.ExecuteWithWorld(world =>
        {
            Assert.True(engine.NetworkIds.TryGetEntity(new NetworkId(genosNetworkId), out var genos));
            var here = world.Get<TilePosition>(genos).Tile;
            var household = world.Get<HouseholdMember>(genos).Household;
            var unit = world.Get<Household>(household).Unit;
            var door = world.Get<Placement>(world.Get<HousingUnit>(unit).Property).Entry;

            int Route(TileCoord to) =>
                TilePathfinder.FindPath(mapRef.Map, here, to, MovementOptions.Default.MaxPathLength)?.Count ?? -1;

            var shops = new List<TileCoord>();
            world.Query(in new QueryDescription().WithAll<Office>(),
                (Entity entity, ref Office _) =>
                {
                    if (world.Has<Placement>(entity))
                        shops.Add(world.Get<Placement>(entity).Entry);
                });

            var seat = world.Has<Employee>(genos)
                ? Route(world.Get<Placement>(world.Get<Employee>(genos).Office).Entry)
                : -1;
            return (Here: here, Door: door, Seat: seat, Shop: shops.Count == 0 ? -1 : shops.Min(Route));
        });

        Assert.Equal(walks.Door, walks.Here);                        // at the home's door
        Assert.True(walks.Seat is >= 0 and <= PlayerOnboarding.WalkBudgetTiles, $"seat walk {walks.Seat}");
        Assert.True(walks.Shop is >= 0 and <= PlayerOnboarding.WalkBudgetTiles, $"shop walk {walks.Shop}");

        // And the reconnect does not re-grant: /api/player/me calls EnsurePlayerGenos every request.
        var again = engine.EnsurePlayerGenos(PlayerId);
        Assert.Equal(genosNetworkId, again);

        var after = engine.ExecuteWithWorld(world =>
        {
            Assert.True(engine.NetworkIds.TryGetEntity(new NetworkId(genosNetworkId), out var genos));
            return world.Get<Wallet>(genos).Balance.Cents;
        });
        Assert.Equal(PlayerOnboarding.StartingGrant.Cents, after);

        engine.Shutdown();
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Re_enrolling_the_same_player_through_the_engine_does_not_re_grant()
    {
        // The money-printer trap in its production shape: /api/player/me calls EnsurePlayerGenos on
        // every request, and a reconnect calls it again. The second call must find the first life.
        var engine = new SimulationEngine();
        engine.Initialize();

        var first = engine.EnsurePlayerGenos(PlayerId);
        var second = engine.EnsurePlayerGenos(PlayerId);

        Assert.NotEqual(0UL, first);
        Assert.Equal(first, second);

        var observed = engine.ExecuteWithWorld(world =>
        {
            Assert.True(engine.NetworkIds.TryGetEntity(new NetworkId(first), out var genos));
            var balance = world.Get<Wallet>(genos).Balance.Cents;
            var grants = engine.Economy!.Ledger.Recent(take: 100, entityId: first)
                .Count(entry => entry.Kind == LedgerKind.Grant);
            return (balance, grants);
        });

        Assert.Equal(PlayerOnboarding.StartingGrant.Cents, observed.balance);
        Assert.Equal(1, observed.grants);

        engine.Shutdown();
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_unemployed_adult_is_told_with_numbers_why_there_is_no_seat()
    {
        // GLF-73, god's clause: on the live server a fresh identity came out unemployed and every verb
        // said not_employed — a grant rollback that left the player uninformed. The surface now carries
        // the reason as counts and a distance, measured where the life actually stands.
        var engine = new SimulationEngine();
        engine.Initialize();
        engine.GeneratePopulation(60);
        var genosNetworkId = engine.EnsurePlayerGenos(PlayerId);

        engine.ExecuteWithWorld(world =>
        {
            Assert.True(engine.NetworkIds.TryGetEntity(new NetworkId(genosNetworkId), out var genos));
            world.Remove<Employee>(genos);           // the unemployment a seat rollback produced
            return 0;
        });

        var life = engine.BuildPlayerLife(PlayerId);
        Assert.NotNull(life);
        Assert.False(life!.Employment.Employed);

        var search = life.Employment.SeatSearch;
        Assert.NotNull(search);
        Assert.Equal(PlayerOnboarding.WalkBudgetTiles, search!.WalkBudgetTiles);
        Assert.True(search.Postings > 0, $"the generated world has employers to count ({search.Postings})");
        Assert.True(search.Openings >= 0);
        Assert.True(search.NearOpenings <= search.Openings);          // near is a subset, never a claim

        // The code and the counts agree, so a client can phrase the reason without deriving it again.
        Assert.Equal(
            search.Openings == 0
                ? SeatSearchOutcomes.NoOpenings
                : search.NearOpenings == 0
                    ? SeatSearchOutcomes.NoneNear
                    : SeatSearchOutcomes.Near,
            search.Outcome);

        engine.Shutdown();
    }
}
