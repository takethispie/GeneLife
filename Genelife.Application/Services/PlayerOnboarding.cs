using Arch.Core;
using Arch.Core.Extensions;
using Genelife.Api.Repositories;
using Genelife.Application.Systems;
using Genelife.Components.Company;
using Genelife.Components.Consumption;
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
    /// <para><b>This is the DESIGN number; <see cref="MovementOptions.MaxPathLength"/> is the GUARD.</b>
    /// 4,096 bounds the route search (≈3.3 µs/expansion, a failed request costs the cap, ~25 % of a tick's
    /// pathfinding budget) and exists because a search bounded only by length sprayed ~20 GB in one tick.
    /// When a walk is refused there, the answer is the geometry — never this constant's
    /// sibling.</para>
    ///
    /// <para><b>Those are two different limits and the second one is the surprise.</b> The cap bounds a
    /// path's length AND the pathfinder's node expansions (<see cref="TilePathfinder"/>), and on open
    /// ground the tie-break expands the whole Manhattan rectangle between start and goal (~N²/2 nodes
    /// for an N-tile route), so a ~90-tile open-ground route already fills 4,096 expansions while a
    /// corridor (a street between blocks) routes far further. That is why this prefers by the REAL call
    /// and reports -1 when the game cannot route the walk at all — see the PR for the measurements.</para>
    ///
    /// <para><b>What the budget is measured from.</b> Since GLF-73 a life that is granted a home is placed
    /// at that home's door, so the mint tile is not where a session starts: the home is chosen so its door
    /// has both a seat and a shop within this budget (<see cref="ChooseHome"/>), and the three published
    /// numbers (<see cref="PlayerOnboarded.UnitWalkTiles"/> and its two siblings) are the walks from the
    /// tile the life actually stands on. When nothing is near enough the grant still happens — a far home
    /// beats a street corner — and the number is stated, not hidden.</para>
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

        // The tile this life is MINTED on: at enrolment the genos has just been placed by the settlement
        // draw. A life that is granted a home is then moved to that home's door (step 2b), so this tile is
        // the fallback — never the place the slice's first session starts from.
        var mintTile = PlayerTile(genos, networkId);

        // 2. The home the grant can carry, chosen so the FIRST SESSION IS WALKABLE: the units the
        //    allocator's own tiers allow (affordable non-shelter, then any non-shelter, then a shelter,
        //    from RankVacant), and inside those tiers the first unit from which BOTH the seat and a shop
        //    are within WalkBudgetTiles (falling back to one with a seat, then to the policy's order).
        //    GLF-61/308 chose the home by the walk from the MINT tile; that meter no longer describes any
        //    walk a player makes — the player is placed at this home's door — so what is preferred now is
        //    the two walks rows 2 and 3 really take, measured FROM THE HOME (GLF-73 consequence (a)).
        var household = Entity.Null;
        var unit = Entity.Null;
        var foodUnits = 0;
        var vacant = adult ? VacantTiers() : new List<UnitCandidate>();
        if (vacant.Count > 0)
        {
            var chosen = ChooseHome(vacant, mintTile);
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

                        // GLF-86 "topped up as it is used": the claimed unit keeps its mark (it is still the
                        // reserve's unit), so the pool is one short — mark one more vacant unit for the next
                        // arrival. Outside any query here, which is the only safe place to add components.
                        HousingReserve.TopUp(world, economy, tick);
                    }
                }
            }
        }

        // 2b. A first life BEGINS WHERE IT LIVES (GLF-73): the genos stands at the door of the home the
        //     grant just assigned, not on the settlement tile it was minted on (~5,100 Manhattan away in
        //     the live world, unroutable under MaxPathLength). This is the rule PlayerSpawnService already
        //     resolves for a housed genos on a restore — "your home's entry, else the map spawn" — applied
        //     at the moment the home becomes theirs, so a session cannot open anywhere else. The entry is
        //     only used when it is walkable: teleporting a genos into water or a wall would be a new defect.
        var liveTile = mintTile;
        TileCoord? homeEntry = null;
        if (unit != Entity.Null && world.IsAlive(unit) && world.Has<HousingUnit>(unit))
        {
            homeEntry = PropertyEntry(world.Get<HousingUnit>(unit).Property);
            if (map is not null && homeEntry is { } door && map.Map.IsWalkable(door))
            {
                MapSpawner.PlaceGenosAt(world, genos, map, door);
                liveTile = door;
            }
        }

        // 3. The seat. A posting is only a vacancy once it has an open SEAT entity, and the hire goes
        //    through the same HiringSystem call a player accepting an offer uses (fee, solvency, index).
        //    A seat WALKS to as well: candidates are ordered by the route from WHERE THE LIFE STANDS (the
        //    home's door after 2b) to the office entry, so the nearest employer that can take the player
        //    wins; walking to work is row 2, so its length is measured from the home.
        var office = Entity.Null;
        var company = Entity.Null;
        var salary = Money.Zero;
        var officeWalkTiles = -1;              // -1 = no seat granted (or no walk to one)
        var hiring = new HiringSystem(world, economy.Employment, economy: economy);

        if (adult)
        {
            foreach (var candidate in PostingCandidates(liveTile))
            {
                // A seat the player cannot walk to is not a grant, it is the refusal the dial renders
                // afterwards ("There is no way to walk there", GLF-77). Only a candidate whose walk is a
                // real route can be hired into; if none is, the life stays unemployed and the surface says
                // why (SeatSearch) instead of publishing a job with no way to reach it. A world with no
                // map has no walk to refuse (the action path's CanWalkTo allows it too), so fixtures and
                // mapless worlds keep the old answer.
                if (map is not null && candidate.WalkTiles < 0)
                    continue;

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

        // 4. The shop the first day's food comes from: the nearest office that can sell, measured from the
        //    same tile as the seat (row 3 must not inherit row 2's anchor problem one hop later). Nothing is
        //    bought here and no inventory is created — this is a measurement of the walk, published with the
        //    other two so a session can prove all three at once.
        var shop = Entity.Null;
        var shopWalkTiles = -1;
        var shops = ShopCandidates(liveTile);
        if (shops.Count > 0 && (map is null || shops[0].WalkTiles >= 0))
        {
            shop = shops[0].Store;
            shopWalkTiles = shops[0].WalkTiles;
        }

        var unitWalkTiles = unit == Entity.Null
            ? -1
            : RoutedTiles(liveTile, homeEntry, requireWithinBudget: false) ?? -1;

        bool TryHirePosting(Entity postingEntity)
        {
            if (!hiring.TryHireApplicant(genos, postingEntity, tick, out _, mayTakeHeldSeat: true))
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
            officeWalkTiles,
            NetworkIdOf(shop),
            shopWalkTiles);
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
        var withSeat = SeatAvailability.PostingsWithASeat(world);

        var candidates = new List<PostingCandidate>();
        world.Query(in new QueryDescription().WithAll<JobPosting>(),
            (Entity entity, ref JobPosting posting) =>
            {
                var hasSeat = SeatAvailability.HasOpenSeat(posting, entity, withSeat);
                var canReserve = SeatAvailability.CanReserve(world, posting);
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
            var byWalk = WalkOrder(a.WalkTiles).CompareTo(WalkOrder(b.WalkTiles));
            if (byWalk != 0) return byWalk;
            var bySeat = b.HasOpenSeat.CompareTo(a.HasOpenSeat);   // an existing seat before a reservation
            if (bySeat != 0) return bySeat;
            return a.NetworkId.CompareTo(b.NetworkId);
        });

        return candidates.Take(MaxPostingAttempts).ToList();
    }

    /// <summary>
    /// The vacant units the grant may carry, in <see cref="HousingAllocator.TryFindBest"/>'s tier order:
    /// affordable non-shelter, then any non-shelter, then shelter. The first non-empty tier is used.
    /// </summary>
    private List<UnitCandidate> VacantTiers()
    {
        // GLF-86: the arrival reserve is asked for FIRST. A player is the only caller that passes
        // includeHeldForArrival, so these units cannot be taken by the town's own population in between —
        // and taking one is what "top up as it is used" is measured on.
        var affordable = allocator.RankVacant(
            StartingGrant, members: 1, includeShelter: false, requireAffordable: true,
            includeHeldForArrival: true);
        if (affordable.Count > 0)
            return HeldFirst(affordable);

        var anyHome = allocator.RankVacant(
            StartingGrant, members: 1, includeShelter: false, includeHeldForArrival: true);
        if (anyHome.Count > 0)
            return HeldFirst(anyHome);

        return HeldFirst(allocator.RankVacant(
            StartingGrant, members: 1, includeShelter: true, includeHeldForArrival: true));
    }

    /// <summary>
    /// The reserve's units first, the rest in the order they already had (GLF-86). A player claim on a
    /// reserved unit is what keeps the town from eating the pool; everything after it is the old fallback.
    /// </summary>
    private List<UnitCandidate> HeldFirst(List<UnitCandidate> candidates)
    {
        if (candidates.Count == 0)
            return candidates;
        var held = new List<UnitCandidate>(candidates.Count);
        var rest = new List<UnitCandidate>(candidates.Count);
        foreach (var candidate in candidates)
            (world.IsAlive(candidate.Unit) && world.Has<Genelife.Components.Housing.HeldForArrival>(candidate.Unit) ? held : rest)
                .Add(candidate);
        if (held.Count == 0)
            return rest;
        held.AddRange(rest);
        return held;
    }

    /// <summary>
    /// The home the grant picks, so that the walks a session actually takes are affordable.
    ///
    /// <para><b>What is preferred, in order:</b> (1) the first unit, in <see cref="VacantTiers"/>'s own
    /// order, whose door has BOTH a seat and a shop within <see cref="WalkBudgetTiles"/> — rows 2 and 3 of
    /// the slice both begin by walking out of the home; (2) failing that, the first unit with a seat that
    /// close; (3) failing that, the first unit with a seat the player can walk to <b>at any legal
    /// distance</b> — GLF-77: on the production world (16,000², 2,500 genoses) the courtesy tiers found no
    /// home with a seat inside 512, and the old fallback then handed the life a home 4,293 Manhattan from
    /// the only seats in town, where the granted job was refused at the door. A long walk is playable; a
    /// walk the pathfinder cannot make is not; (4) failing all of those, the policy's first unit (cheapest,
    /// shelter last). The home is never withheld: a home whose work is a long walk beats a street corner,
    /// and the resulting numbers are published either way.</para>
    ///
    /// <para><b>Why the walk from the mint tile is no longer the meter.</b> GLF-61/308 ranked homes by the
    /// route from the tile the life was minted on — but a granted home now MOVES the life to its door, so
    /// that route is a walk nobody makes. The two routes a first session really spends are home→seat and
    /// home→shop, and this prefers the home that has both (GLF-73 consequence (a)).</para>
    ///
    /// <para><b>Cost.</b> Per candidate that is one <see cref="PostingCandidates"/> pass (one route per
    /// posting) plus one <see cref="ShopCandidates"/> pass, and every route in both is preceded by the
    /// Manhattan pre-check in <see cref="RoutedTiles"/>, so a candidate whose office is further than the
    /// budget away costs arithmetic, not A*. The scan stops at the first home that qualifies.</para>
    /// </summary>
    private UnitCandidate ChooseHome(IReadOnlyList<UnitCandidate> candidates, TileCoord? from)
    {
        if (map is null)
            return candidates[0];              // no walking in this world: the policy's order stands

        var seated = default(UnitCandidate);
        var seatedFound = false;
        var walkable = default(UnitCandidate);
        var walkableFound = false;
        var housed = default(UnitCandidate);
        var housedFound = false;
        foreach (var candidate in candidates)
        {
            if (PropertyEntry(candidate.Property) is not { } entry)
                continue;

            // A door the genos cannot stand on is not a home a life can begin at.
            if (!map.Map.IsWalkable(entry))
                continue;

            if (!housedFound)
            {
                housed = candidate;
                housedFound = true;
            }

            // A seat inside the day's budget is what the slice wants; a seat the player can walk to at
            // all is the floor below that (GLF-77: a seat with no route is not a seat — it is a refusal
            // the dial prints later). Both are remembered, budget first.
            var postingCandidates = PostingCandidates(entry);
            if (!walkableFound && postingCandidates.Any(candidate => candidate.WalkTiles >= 0))
            {
                walkable = candidate;
                walkableFound = true;
            }

            if (!postingCandidates.Any(candidate => candidate.Reachable))
                continue;

            if (!seatedFound)
            {
                seated = candidate;
                seatedFound = true;
            }

            if (ShopCandidates(entry).Any(shop => shop.Reachable))
                return candidate;
        }

        if (seatedFound)
            return seated;
        if (walkableFound)
            return walkable;
        if (housedFound)
            return housed;
        return candidates[0];
    }

    /// <summary>One shop the buy path would sell from, with the walk to its entry.</summary>
    private readonly record struct ShopCandidate(
        Entity Store,
        bool Stocked,
        bool Reachable,
        int WalkTiles,
        ulong NetworkId);

    /// <summary>
    /// Every shop the player could walk to, best first — the counterpart of <see cref="PostingCandidates"/>
    /// for row 3, measured from the same tile.
    ///
    /// <para><b>What a shop is in this world.</b> The grocer is an OFFICE: the buy path resolves any
    /// non-closed <see cref="Office"/> entity (<c>PlayerActionService.TryResolveStore</c>) and
    /// <c>GroceryStoreService</c> keeps one inventory row per catalog item per office. A freshly generated
    /// world has <b>no inventory rows at all</b> and no <c>BuildingKind.Store</c> building (measured: 0 and
    /// 0 on a fresh 60-genos world), and that is not "unstocked": <c>GroceryStoreService.TryQuote</c>
    /// quotes the first-restock price and FULL stock for a store whose inventory has not been materialised
    /// yet, and <c>GroceryStockSystem</c> seeds them on its cadence. So an office without inventory rows
    /// can sell; a store that HAS rows is preferred when its shelves hold stock, which is the only case
    /// where "stocked" narrows the list (a spoiled store must not win over a full one).</para>
    ///
    /// <para><b>Order:</b> reachable within the budget first, then stocked, then shortest walk, then
    /// network id — so the same world always names the same shop.</para>
    /// </summary>
    private List<ShopCandidate> ShopCandidates(TileCoord? from)
    {
        var stocked = new HashSet<Entity>();
        world.Query(in new QueryDescription().WithAll<StoreInventory, StoreStockLink>(),
            (ref StoreInventory inventory, ref StoreStockLink link) =>
            {
                if (inventory.Stock > 0)
                    stocked.Add(link.Store);
            });

        var candidates = new List<ShopCandidate>();
        world.Query(in new QueryDescription().WithAll<Office>(),
            (Entity entity, ref Office office) =>
            {
                if (office.IsClosed)
                    return;
                var entry = PropertyEntry(entity);
                if (entry is null)
                    return;

                var near = RoutedTiles(from, entry, requireWithinBudget: true);
                var walkTiles = near ?? RoutedTiles(from, entry, requireWithinBudget: false) ?? -1;
                candidates.Add(new ShopCandidate(
                    entity, stocked.Contains(entity), Reachable(near), walkTiles, NetworkIdOf(entity)));
            });

        candidates.Sort((a, b) =>
        {
            var byBudget = b.Reachable.CompareTo(a.Reachable);
            if (byBudget != 0) return byBudget;
            var byStock = b.Stocked.CompareTo(a.Stocked);
            if (byStock != 0) return byStock;
            var byWalk = WalkOrder(a.WalkTiles).CompareTo(WalkOrder(b.WalkTiles));
            if (byWalk != 0) return byWalk;
            return a.NetworkId.CompareTo(b.NetworkId);
        });

        return candidates;
    }

    private static bool Reachable(int? walkTiles) => walkTiles is > 0 and <= WalkBudgetTiles;

    /// <summary>
    /// The number a candidate is ordered by — and the reason a candidate with **no route** must not lead.
    ///
    /// <para><b>The sentinel trap (GLF-77).</b> An unroutable walk is stored as <c>-1</c>, so
    /// <c>a.WalkTiles.CompareTo(b.WalkTiles)</c> — the obvious "shortest walk first" — puts the one
    /// candidate the player can never reach at the HEAD of the list. On the production world (16,000²,
    /// 2,500 genoses) that is exactly what happened: 130 postings, **0 routable** from the cheapest vacant
    /// home, the seat was granted on the first <c>-1</c> (4,293 Manhattan away, over the 4,096 cap), and the
    /// dial then refused the walk it had just published a target hint for. A missing route sorts after
    /// every real distance here, never before it.</para>
    /// </summary>
    private static int WalkOrder(int walkTiles) => walkTiles < 0 ? int.MaxValue : walkTiles;

    /// <summary>
    /// The tile the life was minted on: the genos's own tile at enrolment (its settlement draw), or the
    /// map spawn point when it has none. Null with no map — there is no walking to be bounded. Only used
    /// as the fallback anchor now: a granted home moves the life to its door.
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

        // P1g: the seat this reservation adds is a movement of the posting's open-seat and total-seat counts, and the
        // posting's counts are a fold of those movements — a reservation the log never saw would come back as a
        // vacancy nobody holds.
        economy.Emit(new JobSeatReserved(NetworkIdOf(postingEntity), 1, reserved.TotalSeats));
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

        // P1g: the reservation is undone, so both counts move back down.
        economy.Emit(new JobSeatReleased(NetworkIdOf(postingEntity), 1, posting.TotalSeats));
    }

    private ulong NetworkIdOf(Entity entity) =>
        world.IsAlive(entity) && world.Has<NetworkId>(entity)
            ? world.Get<NetworkId>(entity).Value
            : 0UL;
}
