using Arch.Core;
using Genelife.Api.DTOs;
using Genelife.Components.Consumption;
using Genelife.Components.Employment;
using Genelife.Components.Family;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Life;
using Genelife.Components.Player;
using Genelife.Consumption;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Family;
using Genelife.Housing;
using Genelife.Life;
using Genelife.Values;

namespace Genelife.Api.Services;

/// <summary>
/// The household ledger: the ONE player read that publishes what the M03 household screen shows — the
/// header, the members, the period's money, the dwelling, the pantry, the lineage record and the
/// continuity rule.
///
/// <para>
/// <b>Facts, not sentences.</b> Every value is a component field, an enum token, an id, or one documented
/// arithmetic step over those (a day's wage from a cycle's salary, a month's wage from a cycle's salary, a
/// birth year from the stored age). Nothing here composes a word a player reads: the client's
/// <c>HouseholdScreenModel</c> owns every visible string (AC-5).
/// </para>
///
/// <para>
/// <b>What is absent is absent.</b> A fact the simulation does not hold is <c>null</c> — never a zero and
/// never a plausible fabrication. Rooms and floor area, a groceries/basket line, school and fares, a
/// shortfall projection, a mood token, an abroad flag, pantry items and days-of-cover are all listed as
/// gaps in <c>docs/api/household-ledger.md</c>, and none of them appears in this payload.
/// </para>
///
/// <para>
/// Assumes the caller holds the engine lock: every member is invoked from a
/// <c>SimulationEngine</c> lock scope, and this class never takes the lock itself.
/// </para>
/// </summary>
internal sealed class HouseholdLedgerQueries
{
    /// <summary>How far the lineage walk climbs and descends; a record deeper than this is not a tree the screen draws.</summary>
    private const int MaxLineageDepth = 8;

    private readonly SimulationEngine engine;

    public HouseholdLedgerQueries(SimulationEngine engine) => this.engine = engine;

    private EconomyContext? economy => engine.EconomyUnlocked;
    private World? world => engine.WorldUnlocked;
    private SimulationClock clock => engine.ClockState;
    private long tick => engine.TickUnlocked;
    private NetworkIdRegistry networkIds => engine.NetworkIdsUnlocked;
    private RelationshipIndex relationshipIndex => engine.RelationshipIndexUnlocked;
    private GenosActionLedgerStore actionLedgers => engine.ActionLedgersUnlocked;

    private static ulong NetworkIdOf(World world, Entity entity) => SimulationEngine.GetNetworkId(world, entity);

    /// <summary>
    /// Builds the ledger for the household <paramref name="genosNetworkId"/> belongs to, or <c>null</c>
    /// when that genos does not exist, is not alive, or belongs to no household — the three cases the
    /// endpoint answers with a 404 instead of a plausible empty household.
    /// </summary>
    public HouseholdLedgerStatus? Build(ulong genosNetworkId)
    {
        var currentWorld = world;
        var currentEconomy = economy;
        if (currentWorld is null || currentEconomy is null)
            return null;

        if (!networkIds.TryGetEntity(new NetworkId(genosNetworkId), out var genos) ||
            !currentWorld.IsAlive(genos) || !currentWorld.Has<HouseholdMember>(genos))
            return null;

        var householdEntity = currentWorld.Get<HouseholdMember>(genos).Household;
        if (!currentWorld.IsAlive(householdEntity) || !currentWorld.Has<Household>(householdEntity))
            return null;

        var household = currentWorld.Get<Household>(householdEntity);
        var members = LivingMembers(currentWorld, currentEconomy, householdEntity);
        var finance = new HouseholdFinanceService(currentWorld, currentEconomy);
        var unit = ResolveUnit(currentWorld, household);
        var workStartAge = currentEconomy.Life.Policy.WorkStartAge;

        var period = BuildPeriod(currentWorld, currentEconomy, householdEntity, household, unit, members);

        return new HouseholdLedgerStatus(
            NetworkIdOf(currentWorld, householdEntity),
            tick,
            Math.Max(1, clock.TicksPerDay),
            BuildHeader(currentWorld, currentEconomy, householdEntity, household, unit, members, finance, period, workStartAge),
            members.Select(member => BuildMember(currentWorld, member)).ToList(),
            period,
            BuildDwelling(currentWorld, householdEntity, household, unit),
            BuildPantry(currentWorld, householdEntity),
            BuildLineage(currentWorld, genos),
            BuildContinuity(currentWorld, genos, workStartAge));
    }

    /// <summary>
    /// The household's living members, head first then by network id — the same order
    /// <c>HouseholdOccupants</c> publishes, so a screen that lists them reads one order everywhere.
    /// </summary>
    private static List<Entity> LivingMembers(World world, EconomyContext economy, Entity householdEntity)
    {
        var head = world.Has<Household>(householdEntity) ? world.Get<Household>(householdEntity).Head : Entity.Null;
        var members = new List<Entity>();
        foreach (var member in economy.Housing.GetMembers(householdEntity))
        {
            if (!world.IsAlive(member) || world.Has<Dead>(member) || members.Contains(member))
                continue;
            members.Add(member);
        }

        members.Sort((a, b) =>
        {
            var byHead = (a == head ? 0 : 1).CompareTo(b == head ? 0 : 1);
            return byHead != 0 ? byHead : NetworkIdOf(world, a).CompareTo(NetworkIdOf(world, b));
        });
        return members;
    }

    private static Entity ResolveUnit(World world, Household household) =>
        household.Unit != Entity.Null && world.IsAlive(household.Unit) && world.Has<HousingUnit>(household.Unit)
            ? household.Unit
            : Entity.Null;

    private HouseholdLedgerHeader BuildHeader(
        World world,
        EconomyContext economy,
        Entity householdEntity,
        Household household,
        Entity unit,
        IReadOnlyList<Entity> members,
        HouseholdFinanceService finance,
        HouseholdLedgerPeriod period,
        int workStartAge)
    {
        ulong? propertyNetworkId = null;
        string? propertyName = null;
        string? district = null;
        string? unitNumber = null;
        string? tier = null;
        if (unit != Entity.Null)
        {
            var unitData = world.Get<HousingUnit>(unit);
            unitNumber = unitData.UnitNumber;
            tier = unitData.Tier.ToString();
            if (unitData.Property != Entity.Null && world.IsAlive(unitData.Property))
            {
                propertyNetworkId = NetworkIdOf(world, unitData.Property);
                if (world.Has<Property>(unitData.Property))
                {
                    var property = world.Get<Property>(unitData.Property);
                    propertyName = property.Name;
                    district = property.District;
                }
            }
        }

        long? tenancyStartTick = household.MoveInTick > 0 ? household.MoveInTick : null;
        var tenancyAgeDays = tenancyStartTick is { } moved
            ? (int)Math.Max(0, (tick - moved) / Math.Max(1, clock.TicksPerDay))
            : (int?)null;

        var wards = members.Count(member =>
            world.Has<Alive>(member) && world.Get<Alive>(member).Age < workStartAge);

        return new HouseholdLedgerHeader(
            NetworkIdOf(world, householdEntity),
            household.Tenure.ToString(),
            propertyNetworkId,
            unit == Entity.Null ? null : NetworkIdOf(world, unit),
            propertyName,
            district,
            unitNumber,
            tier,
            tenancyStartTick,
            tenancyAgeDays,
            finance.Cash(householdEntity).Cents,
            finance.Savings(householdEntity).Cents,
            period.RentCents,
            period.RentCents == 0 ? 0 : RentPerDay(period.RentCents).Cents,
            household.RentArrears.Cents,
            household.UtilityArrears.Cents,
            // The registry's count, not the living list's: the header states the household's size as the
            // simulation holds it.
            economy.Housing.MemberCount(householdEntity),
            wards,
            period.EarnerCount,
            household.NoUtilities);
    }

    /// <summary>
    /// The month's rent as <c>RentSystem</c> charges it: the lease figure, the shelter fee, or nothing for an
    /// owner — never the lease figure of a tenure the system does not charge. A household with no unit is not
    /// charged at all (the rent pass skips it), so it publishes <c>0</c> rather than a lease figure nothing
    /// collects.
    /// </summary>
    private static Money MonthlyRentCharge(World world, Household household, Entity unit) =>
        unit == Entity.Null
            ? Money.Zero
            : household.Tenure switch
            {
                Tenure.Owner => Money.Zero,
                Tenure.Dependent => Money.Zero,
                Tenure.Sheltered when world.Has<HousingUnit>(unit) =>
                    HousingCostPolicy.ShelterFee(world.Get<HousingUnit>(unit).Tier),
                _ => household.MonthlyRent
            };

    private Money RentPerDay(long rentPerMonthCents) =>
        new Money(rentPerMonthCents).Multiply(1m / Math.Max(1, clock.DaysPerMonth));

    private HouseholdLedgerMember BuildMember(World world, Entity member)
    {
        var seat = world.Has<Employee>(member) ? world.Get<Employee>(member) : (Employee?)null;
        var daysPerPayCycle = Math.Max(1, clock.TicksPerPayCycle / Math.Max(1, clock.TicksPerDay));
        var next = NextEvent(world, member);

        return new HouseholdLedgerMember(
            NetworkIdOf(world, member),
            world.Has<GenName>(member) ? world.Get<GenName>(member).Name : string.Empty,
            world.Has<HouseholdMember>(member)
                ? world.Get<HouseholdMember>(member).Role.ToString()
                : HouseholdRole.Other.ToString(),
            world.Has<Alive>(member) ? world.Get<Alive>(member).Age : 0,
            seat?.Position,
            seat is { } hired ? hired.SalaryPerCycle.Multiply(1m / daysPerPayCycle).Cents : null,
            seat?.SalaryPerCycle.Cents,
            world.Has<Health>(member) ? world.Get<Health>(member).Value : null,
            next?.Code,
            next?.Tick);
    }

    /// <summary>
    /// The next thing the simulation will do that concerns this member, in the day ribbon's own schedule
    /// vocabulary: the action span in flight (<c>action:&lt;type&gt;</c>, whose declared end the action ledger
    /// holds), else the next pay-cycle boundary for an earner (<c>payday</c>), else the next month boundary
    /// the household's charges post on (<c>rent_due</c>). Those are commitments the systems read, never
    /// predictions.
    /// </summary>
    private (string Code, long Tick)? NextEvent(World world, Entity member)
    {
        var networkId = NetworkIdOf(world, member);
        if (networkId != 0 &&
            actionLedgers.TryGet(networkId, out var ledger) &&
            ledger.HasOpen &&
            ledger.OpenExpectedEndTick > ledger.OpenStartTick)
            return ($"action:{ActionToken(world, member, ledger.OpenAction)}", ledger.OpenExpectedEndTick);

        return world.Has<Employee>(member)
            ? ("payday", clock.NextPayCycleBoundary(tick))
            : ("rent_due", clock.NextMonthBoundary(tick));
    }

    /// <summary>
    /// The action span's token in the schedule vocabulary the day ribbon publishes
    /// (<c>ActionType</c>'s name, lower case — <c>work</c>, <c>eat</c>, …). The ledger records the same
    /// span under its own words (<c>work</c>), so the live action's type is preferred and the ledger's
    /// word is the fallback; both name the span that is in flight.
    /// </summary>
    private static string ActionToken(World world, Entity member, string recorded) =>
        world.Has<CurrentAction>(member)
            ? world.Get<CurrentAction>(member).Type.ToString().ToLowerInvariant()
            : recorded;

    private HouseholdLedgerDwelling BuildDwelling(
        World world,
        Entity householdEntity,
        Household household,
        Entity unit)
    {
        var metered = world.Has<HouseholdMeter>(householdEntity);
        var meter = metered ? world.Get<HouseholdMeter>(householdEntity) : default;

        ulong? unitNetworkId = null;
        ulong? propertyNetworkId = null;
        string? tier = null;
        string? unitNumber = null;
        var capacity = 0;
        var occupantCount = 0;
        var overcrowded = false;
        var condemned = false;
        float? condition = null;
        float? propertyCondition = null;
        if (unit != Entity.Null)
        {
            var unitData = world.Get<HousingUnit>(unit);
            unitNetworkId = NetworkIdOf(world, unit);
            tier = unitData.Tier.ToString();
            unitNumber = unitData.UnitNumber;
            capacity = unitData.Capacity;
            occupantCount = unitData.OccupantCount;
            overcrowded = unitData.IsOvercrowded;
            condemned = unitData.IsCondemned;
            condition = unitData.Condition;
            if (unitData.Property != Entity.Null && world.IsAlive(unitData.Property))
            {
                propertyNetworkId = NetworkIdOf(world, unitData.Property);
                if (world.Has<Property>(unitData.Property))
                    propertyCondition = world.Get<Property>(unitData.Property).Condition;
            }
        }

        return new HouseholdLedgerDwelling(
            unitNetworkId,
            propertyNetworkId,
            tier,
            unitNumber,
            capacity,
            occupantCount,
            overcrowded,
            condemned,
            condition,
            propertyCondition,
            metered,
            metered ? meter.WaterLevel.ToString() : null,
            metered ? meter.ElectricityLevel.ToString() : null,
            metered ? meter.Arrears.Cents : 0,
            household.NoUtilities);
    }

    /// <summary>
    /// The month's money, computed with the SAME arithmetic the systems post it with: the wage conversion of
    /// <c>HouseholdFinanceService.MonthlyIncome</c>, the utility bill of <c>RentSystem</c> (the meter tariff
    /// when the household has a meter, the tier estimate otherwise, less the subsidy), the rent the rent
    /// pass charges and the consumer pass's own spend. The total is their arithmetic and nothing else.
    /// </summary>
    private HouseholdLedgerPeriod BuildPeriod(
        World world,
        EconomyContext economy,
        Entity householdEntity,
        Household household,
        Entity unit,
        IReadOnlyList<Entity> members)
    {
        var monthsPerPayCycle = Math.Max(1, clock.TicksPerPayCycle / Math.Max(1, clock.TicksPerMonth));
        var wages = Money.Zero;
        var earners = 0;
        foreach (var member in members)
        {
            if (!world.Has<Employee>(member))
                continue;
            var seat = world.Get<Employee>(member);
            // The integer-cent conversion HouseholdFinanceService.MonthlyIncome makes, so the header and
            // the period reconcile to the same figure the affordability checks read.
            wages += new Money(seat.SalaryPerCycle.Cents / monthsPerPayCycle);
            earners++;
        }

        var occupants = economy.Housing.MemberCount(householdEntity);
        var metered = world.Has<HouseholdMeter>(householdEntity);
        var meter = metered ? world.Get<HouseholdMeter>(householdEntity) : default;
        var tariff = UtilityTariff.FromOptions(economy.UtilityOptions);
        var fullBill = Money.Zero;
        long? water = null;
        long? power = null;
        if (unit != Entity.Null)
        {
            var unitData = world.Get<HousingUnit>(unit);
            if (metered)
            {
                water = tariff.WaterBill(meter.WaterUsage).Cents;
                power = tariff.ElectricityBill(meter.ElectricityUsage).Cents;
                fullBill = new Money(water.Value + power.Value);
            }
            else
            {
                fullBill = HousingCostPolicy.UtilityBill(
                    unitData.Tier,
                    occupants,
                    unitData.Capacity,
                    clock.MonthOfYear(tick),
                    unitData.Condition);
            }
        }

        var subsidy = fullBill.Multiply(
            Math.Clamp(economy.UtilityOptions.SubsidyBasisPoints, 0, 10_000) / 10_000m);
        var utilitiesDue = fullBill - subsidy;
        var rent = MonthlyRentCharge(world, household, unit);

        var consumption = Money.Zero;
        var unmet = Money.Zero;
        foreach (var member in members)
        {
            if (!world.Has<ConsumptionState>(member))
                continue;
            var state = world.Get<ConsumptionState>(member);
            consumption += state.LastCycleSpent;
            unmet += state.UnmetDemand;
        }

        return new HouseholdLedgerPeriod(
            "month",
            (int)(tick / Math.Max(1, clock.TicksPerMonth)) + 1,
            Math.Max(1, clock.DaysPerMonth),
            wages.Cents,
            earners,
            rent.Cents,
            utilitiesDue.Cents,
            water,
            power,
            subsidy.Cents,
            consumption.Cents,
            unmet.Cents,
            (wages - rent - utilitiesDue - consumption).Cents,
            clock.NextPayCycleBoundary(tick),
            clock.NextMonthBoundary(tick));
    }

    private static HouseholdLedgerPantry BuildPantry(World world, Entity householdEntity)
    {
        if (!world.Has<HouseholdPantry>(householdEntity))
            return new HouseholdLedgerPantry(false, 0, 0, null);

        var pantry = world.Get<HouseholdPantry>(householdEntity);
        return new HouseholdLedgerPantry(
            true,
            pantry.FoodUnits,
            pantry.HouseholdGoods,
            pantry.LastPurchaseTick > 0 ? pantry.LastPurchaseTick : null);
    }

    /// <summary>
    /// The family record the relationship index holds for this genos. The counts are the RECORD's (owner
    /// ruling, item 38 §2), never the drawn tree's: <c>KnownCount</c> is the number of nodes this walk found,
    /// <c>GenerationCount</c> the number of levels those nodes occupy.
    /// </summary>
    private HouseholdLedgerLineage BuildLineage(World world, Entity genos)
    {
        var nodes = new List<HouseholdLedgerLineageNode>();
        var placed = new HashSet<Entity>();
        var generations = new SortedSet<int>();

        AddNode(nodes, placed, world, genos, 0, "self", isPlayer: true, generations);

        foreach (var (ancestor, depth) in Walk(world, genos, parents: true))
            AddNode(nodes, placed, world, ancestor, -depth, "parent", isPlayer: false, generations);

        foreach (var (descendant, depth) in Walk(world, genos, parents: false))
            AddNode(nodes, placed, world, descendant, depth, "child", isPlayer: false, generations);

        // Siblings are the children of the player's parents; they sit on the player's own level.
        var siblings = new HashSet<Entity>();
        foreach (var parent in relationshipIndex.ParentsOf(genos))
            foreach (var sibling in relationshipIndex.ChildrenOf(parent))
                if (sibling != genos)
                    siblings.Add(sibling);
        foreach (var sibling in siblings.OrderBy(entity => NetworkIdOf(world, entity)))
            AddNode(nodes, placed, world, sibling, 0, "sibling", isPlayer: false, generations);

        foreach (var partner in relationshipIndex.PartnersOf(genos).OrderBy(entity => NetworkIdOf(world, entity)))
            AddNode(nodes, placed, world, partner, 0, "partner", isPlayer: false, generations);

        foreach (var exPartner in relationshipIndex.ExPartnersOf(genos).OrderBy(entity => NetworkIdOf(world, entity)))
            AddNode(nodes, placed, world, exPartner, 0, "ex-partner", isPlayer: false, generations);

        // A guardian or ward edge is a care relation, so it states no generation — published as absent
        // rather than forced onto the player's level, which would be a fact the record does not hold.
        foreach (var guardian in relationshipIndex.GuardiansOf(genos).OrderBy(entity => NetworkIdOf(world, entity)))
            AddNode(nodes, placed, world, guardian, null, "guardian", isPlayer: false, generations);

        foreach (var ward in relationshipIndex.WardsOf(genos).OrderBy(entity => NetworkIdOf(world, entity)))
            AddNode(nodes, placed, world, ward, null, "ward", isPlayer: false, generations);

        return new HouseholdLedgerLineage(generations.Count, nodes.Count, nodes);
    }

    /// <summary>
    /// Breadth-first along the parent (or child) edges, remembering the depth each relative was found at —
    /// the generation offset the record places that relative at.
    /// </summary>
    private IEnumerable<(Entity Genos, int Depth)> Walk(World world, Entity genos, bool parents)
    {
        var seen = new HashSet<Entity> { genos };
        var frontier = new List<Entity> { genos };
        for (var depth = 1; depth <= MaxLineageDepth && frontier.Count > 0; depth++)
        {
            var next = new List<Entity>();
            foreach (var current in frontier)
            {
                var relatives = parents
                    ? relationshipIndex.ParentsOf(current)
                    : relationshipIndex.ChildrenOf(current);
                foreach (var relative in relatives.OrderBy(entity => NetworkIdOf(world, entity)))
                {
                    if (relative == Entity.Null || !world.IsAlive(relative) || !seen.Add(relative))
                        continue;
                    next.Add(relative);
                    yield return (relative, depth);
                }
            }

            frontier = next;
        }
    }

    private void AddNode(
        List<HouseholdLedgerLineageNode> nodes,
        HashSet<Entity> placed,
        World world,
        Entity entity,
        int? generation,
        string relation,
        bool isPlayer,
        SortedSet<int> generations)
    {
        if (entity == Entity.Null || !world.IsAlive(entity) || !placed.Add(entity))
            return;

        if (generation is { } level)
            generations.Add(level);

        var alive = world.Has<Alive>(entity) ? world.Get<Alive>(entity) : new Alive(0);
        var ageTicks = world.Has<Lifecycle>(entity)
            ? world.Get<Lifecycle>(entity).AgeTicks
            : (long)alive.Age * clock.TicksPerYear;
        long? deathTick = world.Has<Dead>(entity) ? world.Get<Dead>(entity).Tick : null;

        nodes.Add(new HouseholdLedgerLineageNode(
            NetworkIdOf(world, entity),
            world.Has<GenName>(entity) ? world.Get<GenName>(entity).Name : string.Empty,
            generation,
            relation,
            isPlayer,
            clock.YearOf(tick - ageTicks),
            alive.Age,
            deathTick,
            deathTick is { } died ? clock.YearOf(died) : null,
            deathTick is not null && world.Has<Dead>(entity) ? world.Get<Dead>(entity).Cause.ToString() : null,
            BuildPartnerships(world, entity)));
    }

    /// <summary>
    /// One node's partner and ex-partner edges. An ended pairing is the <c>ExPartner</c> edge the relationship
    /// service converts in place at the tick it ends, so its since-tick IS the year the pairing ended; the
    /// partner's own <c>Dead</c> tick is the fact behind a widowhood, and the client says the word.
    /// </summary>
    private List<HouseholdLedgerPartnership> BuildPartnerships(World world, Entity entity)
    {
        var partnerships = new List<HouseholdLedgerPartnership>();

        foreach (var partner in relationshipIndex.PartnersOf(entity).OrderBy(candidate => NetworkIdOf(world, candidate)))
            partnerships.Add(Partnership(world, entity, partner, RelationshipKind.Partner));

        foreach (var exPartner in relationshipIndex.ExPartnersOf(entity).OrderBy(candidate => NetworkIdOf(world, candidate)))
            partnerships.Add(Partnership(world, entity, exPartner, RelationshipKind.ExPartner));

        return partnerships;
    }

    private HouseholdLedgerPartnership Partnership(World world, Entity source, Entity partner, RelationshipKind kind)
    {
        // The edge's own since-tick: for a live pairing the year it began, for an ended one the year it ended
        // (RelationshipService.EndPartnership converts the edge in place at that tick).
        var sinceTick = relationshipIndex.TryGetEdge(source, partner, kind, out var edge) && world.Has<Relationship>(edge)
            ? world.Get<Relationship>(edge).SinceTick
            : 0L;

        var partnerAlive = world.IsAlive(partner);

        // An ended pairing's begin year is NOT held: RelationshipService overwrites the edge's since-tick
        // with the tick it ends. Publishing the end year under "since" would state a fact the record does
        // not have, so an ended edge states its end year only.
        return new HouseholdLedgerPartnership(
            NetworkIdOf(world, partner),
            partnerAlive && world.Has<GenName>(partner) ? world.Get<GenName>(partner).Name : string.Empty,
            kind == RelationshipKind.ExPartner ? null : clock.YearOf(sinceTick),
            kind == RelationshipKind.ExPartner ? clock.YearOf(sinceTick) : null,
            partnerAlive && world.Has<Dead>(partner) ? clock.YearOf(world.Get<Dead>(partner).Tick) : null);
    }

    /// <summary>
    /// The estate rule's fields: the plan <c>HeirResolver</c> resolves on the live record, and the trust release
    /// age the estate settlement converts to ticks.
    /// </summary>
    private HouseholdLedgerContinuity BuildContinuity(World world, Entity genos, int workStartAge)
    {
        var plan = HeirResolver.Resolve(world, relationshipIndex, genos, InheritanceOptions.Default, economy!.Life.Policy);
        var allocations = plan.Allocations
            .Where(allocation => allocation.Heir != Entity.Null && world.IsAlive(allocation.Heir))
            .ToList();

        return new HouseholdLedgerContinuity(
            allocations.Count > 0 ? NetworkIdOf(world, allocations[0].Heir) : null,
            allocations.Count > 1 ? NetworkIdOf(world, allocations[1].Heir) : null,
            workStartAge);
    }
}
