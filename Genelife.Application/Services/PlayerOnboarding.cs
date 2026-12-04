using Arch.Core;
using Arch.Core.Extensions;
using Genelife.Api.Repositories;
using Genelife.Application.Systems;
using Genelife.Components.Company;
using Genelife.Components.Employment;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Map;
using Genelife.Components.Player;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Housing;
using Genelife.Map;
using Genelife.Messages.Events;
using Genelife.Player;
using Genelife.Values;

namespace Genelife.Api.Services;

/// <summary>
/// A newly enrolled player's FIRST life is minted with the state it needs to survive its first day:
/// a spendable wallet, a home with a stocked pantry, and a seat.
///
/// <para><b>Why this is not a client action.</b> A client action needs a target it has to discover
/// (a unit id, a posting id) and a proximity check it has to satisfy, so "can I survive my first
/// day" would depend on the dial and on walking to a door — neither of which exists at enrolment
/// (GLF-58). More importantly it could run twice: a re-submitted action is an ordinary command,
/// while this runs exactly where the LIFE is minted.</para>
///
/// <para><b>Why it cannot double-grant.</b> Two independent guards, and either alone is enough:
/// the caller runs it only when the player PROFILE is new (a reconnect, an heir and a restore all
/// find an existing profile), and <see cref="AlreadyOnboarded"/> refuses a life that already has a
/// wallet, a household or a job. A wallet that re-funded on every login would be a money printer;
/// the tests call this twice and re-enrol the same player, and the balance does not move.</para>
///
/// <para><b>What it mirrors.</b> The world already mints an adult arriving mid-world with exactly
/// these three things: <c>PopulationInflowSystem.TryCreateArrival</c> creates the household, places
/// it with <see cref="HousingAllocator.TryAssignBest"/> and records the starting cash as a
/// <see cref="LedgerKind.Grant"/> with a reference (and <c>PopulationGenerator</c> seeds every
/// generated adult's wallet the same way). This is that same act for a player, with the same kind,
/// the same audit trail and the same "once per life" shape — not a new money source.</para>
///
/// <para><b>What it deliberately does not do:</b> no deposit is charged (the lease action does not
/// charge one either), no shift is invented (a player works by attending their own office,
/// <c>PlayerEmploymentSystem</c>), and nothing here touches rent or pay cadence.</para>
/// </summary>
public sealed class PlayerOnboarding
{
    /// <summary>
    /// The settle-in grant, in the world's currency. Equal to the low end of what the generator
    /// gives a working adult (<c>PopulationGenerator</c>: 400-600), and about three to five months
    /// of the cheapest vacant unit's rent, so the first pay cycle can arrive before arrears do.
    /// </summary>
    public static readonly Money StartingGrant = Money.FromUnits(400m);

    /// <summary>Meals in the larder at move-in: six food units (a grocery meal spends 1-3).</summary>
    public const int StarterFoodUnits = 6;

    /// <summary>How many open postings enrolment will try before giving up on the job half.</summary>
    private const int MaxPostingAttempts = 20;

    /// <summary>
    /// How far from the player's spawn tile a granted home (and seat) may be, in ROUTED TILES — the
    /// length of the path the pathfinder actually returns, not a straight-line estimate.
    ///
    /// <para><b>Why 512.</b> The slice's day is 9,600 ticks at 20 ticks/s = <b>480 real seconds</b> and
    /// a player walks at <see cref="MovementOptions.PlayerSpeedTilesPerSecond"/> = <b>4 tiles/s</b>, so
    /// 512 tiles is <b>128 seconds</b> — a quarter of a day, which is what row 1 of the milestone can
    /// afford to spend walking. It also sits <b>8x under</b> the production routing cap
    /// <see cref="MovementOptions.MaxPathLength"/> (<b>4,096</b> tiles), the number the pathfinder is
    /// actually called with, so a "reachable" home is both walkable and affordable.</para>
    ///
    /// <para><b>Those are two different limits and the second one is the surprise.</b> The cap bounds a
    /// path's length AND the pathfinder's node expansions (<see cref="TilePathfinder"/>), and on open
    /// ground the tie-break expands the whole Manhattan rectangle between start and goal (~N²/2 nodes
    /// for an N-tile route), so a ~90-tile open-ground route already fills 4,096 expansions while a
    /// corridor (a street between blocks) routes far further. That is why this prefers by the REAL call
    /// and reports -1 when the game cannot route the walk at all — see the PR for the measurements.</para>
    ///
    /// <para><b>When nothing is within the budget</b> the grant still happens — a far home beats a
    /// street corner — and <see cref="PlayerOnboarded.UnitWalkTiles"/> carries the real routed distance
    /// (or -1 when even the full 4,096-tile path fails), so the far placement is stated, not hidden.</para>
    /// </summary>
    public const int WalkBudgetTiles = 512;

    private readonly World world;
    private readonly EconomyContext economy;
    private readonly HouseholdRepository households;
    private readonly HousingAllocator allocator;
    private readonly MapContext? map;

    public PlayerOnboarding(World world, EconomyContext economy, NetworkIdRegistry networkIds, MapContext? map = null)
    {
        this.world = world;
        this.economy = economy;
        this.map = map;
        households = new HouseholdRepository(world, networkIds, economy);
        allocator = new HousingAllocator(world, economy);
    }

    /// <summary>
    /// Give one freshly minted player life its starting state. Returns what was actually granted, or
    /// null when the life was already onboarded (the money-printer guard) or the world is not usable.
    ///
    /// <para>Each half is best-effort and independent: a world with no vacant unit still funds and
    /// hires, a world with no open seat still funds and houses. The result says which, and
    /// <see cref="PlayerOnboarded"/> carries the same facts.</para>
    /// </summary>
    public PlayerOnboarded? TryOnboard(string playerId, Entity genos, long tick)
    {
        if (string.IsNullOrWhiteSpace(playerId) || !world.IsAlive(genos) || world.Has<Dead>(genos))
            return null;
        if (AlreadyOnboarded(genos))
            return null;

        var networkId = NetworkIdOf(genos);

        // 1. The money. Ledgered as a GRANT (the world's own kind for a starting balance), before the
        //    home so the unit can be chosen against a real income figure.
        LifeSystemHelpers.EnsureWallet(world, genos);
        ref var wallet = ref world.Get<Wallet>(genos);
        wallet.Balance += StartingGrant;
        economy.Ledger.Record(
            Guid.NewGuid(),
            tick,
            LedgerKind.Grant,
            null,
            networkId,
            StartingGrant,
            "player.onboarding.grant",
            "enrolment");

        // A minor cannot head a household or hold a seat (HouseholdRepository refuses a child head), so
        // a player-controlled child gets the wallet only; a guardian covers the rest. Every minted
        // player life is an adult — this guards the admin SetOwner-of-a-child edge.
        var adult = !world.Has<Alive>(genos) || world.Get<Alive>(genos).Age >= economy.Life.Policy.WorkStartAge;

        // The spawn tile the walk to a home or a seat starts from. At enrolment the genos has just been
        // placed at the map spawn; with no map there is no walking and reachability cannot be judged.
        var spawnTile = PlayerTile(genos, networkId);

        // 2. The home: nearest WALKABLE unit the grant can carry. The grant's tiers are
        //    HousingAllocator.TryFindBest's (affordable non-shelter, then any non-shelter, then a
        //    shelter); inside a tier the choice is the shortest route from the spawn, with RankVacant's
        //    rent order breaking ties and standing in as the fallback when nothing is within the budget.
        var household = Entity.Null;
        var unit = Entity.Null;
        var foodUnits = 0;
        var unitWalkTiles = 0;
        var vacant = adult ? VacantTiers() : new List<UnitCandidate>();
        if (vacant.Count > 0)
        {
            var chosen = ChooseByWalk(vacant, spawnTile, candidate => PropertyEntry(candidate.Property),
                out unitWalkTiles);
            var householdId = households.Create(networkId, tick);
            if (households.TryGet(householdId, out household))
            {
                if (world.IsAlive(chosen.Unit) && world.Has<HousingUnit>(chosen.Unit) &&
                    world.Get<HousingUnit>(chosen.Unit).IsVacant &&
                    allocator.TryAssign(household, chosen.Unit, Tenure.Renter, tick))
                {
                    unit = economy.Housing.UnitOf(household);
                    if (unit != Entity.Null)
                    {
                        var lease = new PlayerHousing(household, unit, tick, Money.Zero);
                        if (world.Has<PlayerHousing>(genos))
                            world.Get<PlayerHousing>(genos) = lease;
                        else
                            world.Add(genos, lease);

                        var pantry = new HouseholdPantry
                        {
                            FoodUnits = StarterFoodUnits,
                            LastPurchaseTick = tick
                        };
                        if (world.Has<HouseholdPantry>(household))
                            world.Get<HouseholdPantry>(household) = pantry;
                        else
                            world.Add(household, pantry);
                        foodUnits = StarterFoodUnits;
                    }
                }
            }
        }

        // 3. The seat. A posting is only a vacancy once it has an open SEAT entity, and the hire goes
        //    through the same HiringSystem call a player accepting an offer uses (fee, solvency, index).
        //    A seat WALKS to as well: candidates are ordered by the route from the spawn to the office
        //    entry, so the nearest employer that can take the player wins; walking to work is row 2.
        var office = Entity.Null;
        var company = Entity.Null;
        var salary = Money.Zero;
        var officeWalkTiles = 0;
        var hiring = new HiringSystem(world, economy.Employment, economy: economy);

        if (adult)
        {
            foreach (var candidate in PostingCandidates(spawnTile))
            {
                // A seat that already exists (a world where someone has left re-posts one) is taken as
                // it is; otherwise the office must still have capacity for one more. A freshly generated
                // world has NO open seat by construction: the generator sizes seats at workers x
                // (1 - unemployment) and DirectHire fills every one, so every posting closes while the
                // office keeps spare capacity. The PO's shape is "signing in grants a job", so enrolment
                // reserves one seat — the same OpenPosition/OpenSeats accounting RepostSeat uses when an
                // employee leaves — and the company still pays the real recruitment fee through TryHire.
                var reserved = Entity.Null;
                if (!candidate.HasOpenSeat)
                {
                    var posting = world.Get<JobPosting>(candidate.Posting);
                    reserved = ReserveSeat(candidate.Posting, in posting);
                    if (reserved == Entity.Null)
                        continue;
                }

                if (TryHirePosting(candidate.Posting))
                {
                    officeWalkTiles = candidate.WalkTiles;
                    break;
                }

                if (reserved != Entity.Null)
                    ReleaseSeat(reserved, candidate.Posting);
            }
        }

        if (office != Entity.Null)
        {
            var employment = new PlayerEmployment(office, tick, PlayerEmploymentSource.Onboarding);
            if (world.Has<PlayerEmployment>(genos))
                world.Get<PlayerEmployment>(genos) = employment;
            else
                world.Add(genos, employment);
        }

        bool TryHirePosting(Entity postingEntity)
        {
            if (!hiring.TryHireApplicant(genos, postingEntity, tick, out _))
                return false;

            var posting = world.Get<JobPosting>(postingEntity);
            office = posting.Office;
            company = posting.Company;
            salary = posting.SalaryPerCycle;
            return true;
        }

        var result = new PlayerOnboarded(
            playerId,
            networkId,
            StartingGrant.Cents,
            NetworkIdOf(household),
            NetworkIdOf(unit),
            foodUnits,
            NetworkIdOf(office),
            NetworkIdOf(company),
            salary.Cents,
            tick,
            unitWalkTiles,
            officeWalkTiles);
        economy.Emit(result);
        return result;
    }

    /// <summary>
    /// The money-printer guard: a life that already owns anything is not a new enrolment. Checks the
    /// three things this method gives, so a second run (or any earlier life) is a no-op.
    /// </summary>
    private bool AlreadyOnboarded(Entity genos) =>
        world.Has<Wallet>(genos) ||
        world.Has<HouseholdMember>(genos) ||
        world.Has<Employee>(genos);

    /// <summary>One posting a first-day seat may be taken or reserved on, with the walk to its office.</summary>
    private readonly record struct PostingCandidate(
        Entity Posting,
        bool HasOpenSeat,
        bool Reachable,
        int WalkTiles,
        ulong NetworkId);

    /// <summary>
    /// Every posting the player could be hired on, WALKING ORDER: seats reachable within
    /// <see cref="WalkBudgetTiles"/> first (nearest first), then the rest by their full-path distance,
    /// then network id — so the same world always makes the same choice and a test can name it.
    ///
    /// <para>A posting with <c>OpenSeats &gt; 0</c> but no seat entity is NOT a vacancy; one whose
    /// office is closed or full cannot take a reserved seat. Both are dropped here rather than at the
    /// hire, which is where the capacity bound lives.</para>
    /// </summary>
    private List<PostingCandidate> PostingCandidates(TileCoord? from)
    {
        var withSeat = new HashSet<Entity>();
        world.Query(in new QueryDescription().WithAll<OpenPosition>(),
            (Entity entity, ref OpenPosition seat) => withSeat.Add(seat.Posting));

        var candidates = new List<PostingCandidate>();
        world.Query(in new QueryDescription().WithAll<JobPosting>(),
            (Entity entity, ref JobPosting posting) =>
            {
                var hasSeat = !posting.IsClosed && posting.OpenSeats > 0 && withSeat.Contains(entity);
                var canReserve = posting.Office != Entity.Null &&
                                 world.IsAlive(posting.Office) &&
                                 !world.Get<Office>(posting.Office).IsClosed &&
                                 OfficeSeatAccounting.AvailableSeats(world, posting.Office) > 0;
                if (!hasSeat && !canReserve)
                    return;

                // Within the day's walking budget, or — when nothing is that near — the full-path
                // distance, so "nearest" still decides among the far ones. -1 = no route at all.
                var entry = PropertyEntry(posting.Office);
                var near = RoutedTiles(from, entry, requireWithinBudget: true);
                var walkTiles = near ?? RoutedTiles(from, entry, requireWithinBudget: false) ?? -1;
                candidates.Add(new PostingCandidate(
                    entity, hasSeat, Reachable(near), walkTiles, NetworkIdOf(entity)));
            });

        candidates.Sort((a, b) =>
        {
            var byBudget = b.Reachable.CompareTo(a.Reachable);
            if (byBudget != 0) return byBudget;
            var byWalk = a.WalkTiles.CompareTo(b.WalkTiles);
            if (byWalk != 0) return byWalk;
            var bySeat = b.HasOpenSeat.CompareTo(a.HasOpenSeat);   // an existing seat before a reservation
            if (bySeat != 0) return bySeat;
            return a.NetworkId.CompareTo(b.NetworkId);
        });

        return candidates.Take(MaxPostingAttempts).ToList();
    }

    /// <summary>
    /// Choose among candidates by WALK from the spawn: the shortest route wins, and among equals the
    /// candidate's own order (for units, <see cref="HousingAllocator.RankVacant"/>'s policy: cheapest
    /// first, shelter last). When nothing routes within the budget the FIRST candidate is still
    /// granted — a far home beats a street corner — and <paramref name="walkTiles"/> reports its full
    /// path distance (or -1 when even <c>MaxPathLength</c> cannot route it), so the far placement is
    /// stated rather than hidden.
    /// </summary>
    /// <summary>
    /// The vacant units the grant may carry, in <see cref="HousingAllocator.TryFindBest"/>'s tier order:
    /// affordable non-shelter, then any non-shelter, then shelter. The first non-empty tier is used.
    /// </summary>
    private List<UnitCandidate> VacantTiers()
    {
        var affordable = allocator.RankVacant(
            StartingGrant, members: 1, includeShelter: false, requireAffordable: true);
        if (affordable.Count > 0)
            return affordable;

        var anyHome = allocator.RankVacant(StartingGrant, members: 1, includeShelter: false);
        if (anyHome.Count > 0)
            return anyHome;

        return allocator.RankVacant(StartingGrant, members: 1, includeShelter: true);
    }

    private T ChooseByWalk<T>(IReadOnlyList<T> candidates, TileCoord? from, Func<T, TileCoord?> entry, out int walkTiles)
    {
        walkTiles = 0;
        if (from is null || map is null)
            return candidates[0];              // no walking in this world: the policy's order stands

        var best = candidates[0];
        var bestTiles = int.MaxValue;
        var found = false;
        foreach (var candidate in candidates)
        {
            var tiles = RoutedTiles(from, entry(candidate), requireWithinBudget: true);
            if (tiles is not { } routed || !Reachable(routed) || routed >= bestTiles)
                continue;
            best = candidate;
            bestTiles = routed;
            found = true;
        }

        if (found)
        {
            walkTiles = bestTiles;
            return best;
        }

        var fallback = candidates[0];
        walkTiles = RoutedTiles(from, entry(fallback), requireWithinBudget: false) ?? -1;
        return fallback;
    }

    private static bool Reachable(int? walkTiles) => walkTiles is > 0 and <= WalkBudgetTiles;

    /// <summary>
    /// The tile the walk starts from: the genos's own tile at enrolment (its map spawn), or the map
    /// spawn point when it has none. Null with no map — there is no walking to be bounded.
    /// </summary>
    private TileCoord? PlayerTile(Entity genos, ulong networkId)
    {
        if (world.IsAlive(genos) && world.Has<TilePosition>(genos))
            return world.Get<TilePosition>(genos).Tile;
        if (map is null)
            return null;
        return MapSpawner.FindSpawn(map, networkId);
    }

    /// <summary>The tile a walk to a building ends at: the placement's entry, or null when there is none.</summary>
    private TileCoord? PropertyEntry(Entity building) =>
        world.IsAlive(building) && world.Has<Placement>(building)
            ? world.Get<Placement>(building).Entry
            : null;

    /// <summary>
    /// ROUTED distance in tiles, or null when the game cannot route it at all.
    ///
    /// <para><b>Two bounds, not one.</b> The pathfinder is called with the production cap
    /// (<see cref="MovementOptions.MaxPathLength"/> = 4,096, which bounds a path's length AND its
    /// expansions — see <see cref="TilePathfinder.FindPath(WorldMap, TileCoord, TileCoord, int, out int)"/>),
    /// so a non-null answer is a route the game really walks. <paramref name="requireWithinBudget"/>
    /// additionally rejects anything whose straight-line (Manhattan) distance already exceeds
    /// <see cref="WalkBudgetTiles"/> — a route is never shorter than that — which keeps the selection
    /// pass from running A* for candidates that cannot qualify.</para>
    /// </summary>
    private int? RoutedTiles(TileCoord? from, TileCoord? to, bool requireWithinBudget)
    {
        if (from is not { } start || to is not { } target || map is null)
            return null;

        var straight = start.ManhattanDistanceTo(target);
        if (requireWithinBudget && straight > WalkBudgetTiles)
            return null;
        if (straight > MovementOptions.Default.MaxPathLength)
            return null;

        return TilePathfinder.FindPath(map.Map, start, target, MovementOptions.Default.MaxPathLength)?.Count;
    }

    /// <summary>
    /// Reserve one seat on an existing posting, using the same accounting a re-posted seat uses
    /// (<see cref="LifeSystemHelpers"/>'s RepostSeat): a real <see cref="OpenPosition"/> entity, one more
    /// open seat, one more total seat, and the posting re-opened. Returns the seat entity, or
    /// <see cref="Entity.Null"/> when the posting vanished.
    /// </summary>
    private Entity ReserveSeat(Entity postingEntity, in JobPosting posting)
    {
        if (!world.IsAlive(postingEntity) || !world.Has<JobPosting>(postingEntity))
            return Entity.Null;

        var seat = world.Create(new OpenPosition(postingEntity));
        var reserved = posting;
        reserved.OpenSeats++;
        reserved.TotalSeats++;
        reserved.IsClosed = false;
        world.Get<JobPosting>(postingEntity) = reserved;
        OfficeSeatAccounting.RefreshUsedSeats(world, posting.Office);
        return seat;
    }

    /// <summary>Undo a reservation whose hire failed, so a refused company leaves no phantom seat.</summary>
    private void ReleaseSeat(Entity seat, Entity postingEntity)
    {
        if (world.IsAlive(seat))
            world.Destroy(seat);

        if (!world.IsAlive(postingEntity) || !world.Has<JobPosting>(postingEntity))
            return;

        var posting = world.Get<JobPosting>(postingEntity);
        posting.OpenSeats = Math.Max(0, posting.OpenSeats - 1);
        posting.TotalSeats = Math.Max(0, posting.TotalSeats - 1);
        posting.IsClosed = posting.OpenSeats == 0;
        world.Get<JobPosting>(postingEntity) = posting;
        if (world.IsAlive(posting.Office))
            OfficeSeatAccounting.RefreshUsedSeats(world, posting.Office);
    }

    private ulong NetworkIdOf(Entity entity) =>
        world.IsAlive(entity) && world.Has<NetworkId>(entity)
            ? world.Get<NetworkId>(entity).Value
            : 0UL;
}