using Arch.Core;
using Arch.Core.Extensions;
using Genelife.Components.Housing;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Messages.Events;
using Genelife.Values;

namespace Genelife.Housing;

public readonly record struct UnitCandidate(
    Entity Unit,
    Entity Property,
    HousingTier Tier,
    Money Rent,
    int Capacity,
    int Occupants,
    float Condition,
    float Neighbourhood);

/// <summary>
/// Deterministic allocation and move-in logic shared by assignment, eviction,
/// voluntary moves and admin commands.
/// </summary>
public sealed class HousingAllocator
{
    private readonly World world;
    private readonly EconomyContext economy;
    private readonly HousingRegistry registry;
    private readonly HouseholdFinanceService finance;
    private HousingUnitIndex? cachedIndex;

    public HousingAllocator(World world, EconomyContext economy)
    {
        this.world = world;
        this.economy = economy;
        registry = economy.Housing;
        finance = new HouseholdFinanceService(world, economy);
    }

    public Money MarketRent(Entity unit)
    {
        if (!world.IsAlive(unit) || !world.Has<HousingUnit>(unit))
            return Money.Zero;

        var data = world.Get<HousingUnit>(unit);
        var conditionFactor = 0.6m + 0.4m * (decimal)Math.Clamp(data.Condition, 0f, 1f);
        return data.BaseRent
            .Multiply(registry.Market.Index)
            .Multiply(conditionFactor)
            .Max(Money.Zero);
    }

    public List<UnitCandidate> RankVacant(
        Money monthlyIncome,
        int members,
        bool includeShelter = true,
        bool requireAffordable = false,
        HousingTier? maxTier = null,
        bool includeHeldForArrival = false)
    {
        var candidates = new List<UnitCandidate>();
        foreach (var unit in registry.VacantUnits())
        {
            if (!world.IsAlive(unit) || !world.Has<HousingUnit>(unit))
                continue;

            // GLF-86: a unit in the arrival reserve is not a unit the town's own population may bid for.
            // Only the enrolment grant asks for them (includeHeldForArrival), and it asks FIRST.
            if (!includeHeldForArrival && world.Has<HeldForArrival>(unit))
                continue;

            var data = world.Get<HousingUnit>(unit);
            if (!world.IsAlive(data.Property) || !world.Has<Property>(data.Property))
                continue;
            if (data.Condition < HousingCostPolicy.UninhabitableThreshold)
                continue;
            if (data.Tier == HousingTier.Shelter && !includeShelter)
                continue;
            if (maxTier is not null && data.Tier > maxTier.Value)
                continue;
            if (data.Tier != HousingTier.Shelter && data.Capacity < members)
                continue;

            var property = world.Get<Property>(data.Property);
            var rent = MarketRent(unit);
            if (requireAffordable && monthlyIncome.IsPositive &&
                rent > monthlyIncome.Multiply(economy.HousingOptions.AffordabilityRatio))
                continue;

            candidates.Add(new UnitCandidate(
                unit,
                data.Property,
                data.Tier,
                rent,
                data.Capacity,
                registry.MemberCount(registry.HouseholdIn(unit)),
                data.Condition,
                property.NeighbourhoodScore));
        }

        candidates.Sort((a, b) =>
        {
            var byRent = a.Rent.Cents.CompareTo(b.Rent.Cents);
            if (byRent != 0)
                return byRent;
            var byShelter = (a.Tier == HousingTier.Shelter ? 1 : 0)
                .CompareTo(b.Tier == HousingTier.Shelter ? 1 : 0);
            if (byShelter != 0)
                return byShelter;
            var byNeighbourhood = b.Neighbourhood.CompareTo(a.Neighbourhood);
            if (byNeighbourhood != 0)
                return byNeighbourhood;
            var byCondition = a.Condition.CompareTo(b.Condition);
            if (byCondition != 0)
                return byCondition;

            // GLF-96: a FINAL tie-break, so the order is total. Without it, `List.Sort` (unstable) leaves
            // equal-rent, equal-tier, equal-neighbourhood, equal-condition units in the order the vacant set
            // handed them over — and that set is a HashSet<Entity>, whose enumeration order follows entity
            // hashes. Entity ids are process-global, so the same world built after a different amount of
            // prior work (a full suite vs a single test) could allocate different homes to the same
            // households, i.e. "same world, different answer". Creation order is the deterministic tie-break.
            return a.Unit.Id.CompareTo(b.Unit.Id);
        });

        return candidates;
    }

    /// <summary>
    /// Single-pass selection of the best vacant unit under the same ordering
    /// <see cref="RankVacant"/> sorts by, WITHOUT materialising and sorting the
    /// whole candidate list. Callers only ever need the best candidate, and a
    /// vacant-unit list per household is the dominant allocation in the monthly
    /// housing pass, so this keeps the allocation O(1) per call.
    /// </summary>
    public bool TrySelectBest(
        Money monthlyIncome,
        int members,
        bool includeShelter,
        bool requireAffordable,
        HousingTier? maxTier,
        Entity excludeUnit,
        bool preferNeighbourhood,
        out UnitCandidate best,
        HousingUnitIndex? index = null,
        bool includeHeldForArrival = false)
    {
        best = default;
        var found = false;

        foreach (var unit in registry.VacantUnits())
        {
            if (unit == excludeUnit)
                continue;

            // GLF-86: the shared allocation path (moves, evictions, inflow) never takes a reserved unit.
            if (!includeHeldForArrival && world.Has<HeldForArrival>(unit))
                continue;

            if (index is not null)
            {
                // The per-unit invariants were hoisted into the per-pass index, so a
                // candidate is two array reads instead of ~10 component reads. Only
                // the per-call filters remain here.
                if (!index.IsValid(unit))
                    continue;
                ref readonly var indexed = ref index.GetRef(unit);
                if (!PassesStructuralFilters(indexed.Tier, indexed.Capacity, indexed.Condition,
                        includeShelter, maxTier, members) ||
                    !PassesAffordability(indexed.Rent, monthlyIncome, requireAffordable))
                    continue;

                if (!found ||
                    (preferNeighbourhood
                        ? IsBetterForMove(indexed, best)
                        : IsBetterByRank(indexed, best)))
                {
                    best = indexed;
                    found = true;
                }
                continue;
            }

            if (!TryBuildCandidate(unit, monthlyIncome, members, includeShelter, requireAffordable, maxTier,
                    out var candidate))
                continue;

            if (!found ||
                (preferNeighbourhood
                    ? IsBetterForMove(candidate, best)
                    : IsBetterByRank(candidate, best)))
            {
                best = candidate;
                found = true;
            }
        }

        return found;
    }

    /// <summary>
    /// Snapshots every housing unit's allocation invariants for the duration of a
    /// pass (see <see cref="HousingUnitIndex"/>). A caller that makes many selection
    /// attempts in a row - a monthly housing pass makes one per household - builds
    /// this once and threads it through <see cref="TrySelectBest"/>; a one-off caller
    /// passes null and reads the live components instead.
    ///
    /// The indexed fields (tier, capacity, condition, neighbourhood, market rent,
    /// occupant count) are stable for the whole pass: housing movement only flips
    /// IsVacant/OccupantCount, and OccupantCount does not take part in the ordering,
    /// so a lazily-built index selects the exact same unit the live reads would.
    /// </summary>
    public HousingUnitIndex BuildUnitIndex()
    {
        // The buffer is reused across passes (this allocator is long-lived) and grows
        // on demand to the highest entity id it meets, so after the first pass a
        // steady-state pass allocates nothing.
        var index = cachedIndex ??= new HousingUnitIndex();
        index.Clear();

        var query = new QueryDescription().WithAll<HousingUnit>();
        world.Query(in query, (Entity unit, ref HousingUnit data) =>
        {
            if (!world.IsAlive(data.Property) || !world.Has<Property>(data.Property))
                return;

            var property = world.Get<Property>(data.Property);
            index.Set(unit, new UnitCandidate(
                unit,
                data.Property,
                data.Tier,
                MarketRent(unit),
                data.Capacity,
                registry.MemberCount(registry.HouseholdIn(unit)),
                data.Condition,
                property.NeighbourhoodScore));
        });
        return index;
    }

    /// <summary>
    /// Best vacant unit of a single tier (used for the shelter fallback), same
    /// single-pass shape as <see cref="TrySelectBest"/>.
    /// </summary>
    public bool TrySelectBestShelter(
        Money monthlyIncome,
        int members,
        Entity excludeUnit,
        out UnitCandidate best,
        HousingUnitIndex? index = null)
    {
        best = default;
        var found = false;

        foreach (var unit in registry.VacantUnits())
        {
            if (unit == excludeUnit)
                continue;

            if (index is not null)
            {
                if (!index.IsValid(unit))
                    continue;
                ref readonly var indexed = ref index.GetRef(unit);
                if (indexed.Tier != HousingTier.Shelter ||
                    !PassesStructuralFilters(indexed.Tier, indexed.Capacity, indexed.Condition,
                        includeShelter: true, maxTier: null, members: members))
                    continue;

                if (!found || IsBetterByRank(indexed, best))
                {
                    best = indexed;
                    found = true;
                }
                continue;
            }

            if (!TryBuildCandidate(unit, monthlyIncome, members, includeShelter: true, requireAffordable: false,
                    maxTier: null, out var candidate))
                continue;

            if (candidate.Tier != HousingTier.Shelter)
                continue;

            if (!found || IsBetterByRank(candidate, best))
            {
                best = candidate;
                found = true;
            }
        }

        return found;
    }

    /// <summary>
    /// The per-call filters every candidate must pass regardless of where its
    /// fields came from (live components or the per-pass index): uninhabitable
    /// condition, shelter opt-out, the tier cap and the size requirement. Rent
    /// affordability is a separate check (it needs the computed rent).
    /// </summary>
    private static bool PassesStructuralFilters(
        HousingTier tier,
        int capacity,
        float condition,
        bool includeShelter,
        HousingTier? maxTier,
        int members)
    {
        if (condition < HousingCostPolicy.UninhabitableThreshold)
            return false;
        if (tier == HousingTier.Shelter && !includeShelter)
            return false;
        if (maxTier is not null && tier > maxTier.Value)
            return false;
        if (tier != HousingTier.Shelter && capacity < members)
            return false;
        return true;
    }

    private bool PassesAffordability(Money rent, Money monthlyIncome, bool requireAffordable) =>
        !requireAffordable ||
        !monthlyIncome.IsPositive ||
        rent <= monthlyIncome.Multiply(economy.HousingOptions.AffordabilityRatio);

    private bool TryBuildCandidate(
        Entity unit,
        Money monthlyIncome,
        int members,
        bool includeShelter,
        bool requireAffordable,
        HousingTier? maxTier,
        out UnitCandidate candidate)
    {
        candidate = default;

        if (!world.IsAlive(unit) || !world.Has<HousingUnit>(unit))
            return false;

        var data = world.Get<HousingUnit>(unit);
        if (!world.IsAlive(data.Property) || !world.Has<Property>(data.Property))
            return false;
        if (!PassesStructuralFilters(data.Tier, data.Capacity, data.Condition, includeShelter, maxTier, members))
            return false;

        var property = world.Get<Property>(data.Property);
        var rent = MarketRent(unit);
        if (!PassesAffordability(rent, monthlyIncome, requireAffordable))
            return false;

        candidate = new UnitCandidate(
            unit,
            data.Property,
            data.Tier,
            rent,
            data.Capacity,
            registry.MemberCount(registry.HouseholdIn(unit)),
            data.Condition,
            property.NeighbourhoodScore);
        return true;
    }

    /// <summary>RankVacant's ordering: rent asc, non-shelter first, neighbourhood desc, condition asc.</summary>
    private static bool IsBetterByRank(in UnitCandidate a, in UnitCandidate b)
    {
        var byRent = a.Rent.Cents.CompareTo(b.Rent.Cents);
        if (byRent != 0)
            return byRent < 0;
        var byShelter = (a.Tier == HousingTier.Shelter ? 1 : 0)
            .CompareTo(b.Tier == HousingTier.Shelter ? 1 : 0);
        if (byShelter != 0)
            return byShelter < 0;
        var byNeighbourhood = b.Neighbourhood.CompareTo(a.Neighbourhood);
        if (byNeighbourhood != 0)
            return byNeighbourhood < 0;
        var byCondition = a.Condition.CompareTo(b.Condition);
        if (byCondition != 0)
            return byCondition < 0;
        // GLF-96: total ordering, so the winner does not depend on HashSet enumeration order / entity ids.
        return a.Unit.Id < b.Unit.Id;
    }

    /// <summary>
    /// Voluntary-move ordering: neighbourhood desc, then rent asc, then creation order (GLF-96 — a total
    /// order, so the choice cannot depend on the vacant set's HashSet enumeration order).
    /// </summary>
    private static bool IsBetterForMove(in UnitCandidate candidate, in UnitCandidate current) =>
        candidate.Neighbourhood > current.Neighbourhood ||
        (Math.Abs(candidate.Neighbourhood - current.Neighbourhood) < 0.001f &&
         (candidate.Rent < current.Rent ||
          (candidate.Rent == current.Rent && candidate.Unit.Id < current.Unit.Id)));

    public bool TryFindBest(
        Entity household,
        out Entity unit,
        out bool sheltered,
        bool includeShelter = true,
        Money? incomeOverride = null,
        Entity excludeUnit = default,
        HousingUnitIndex? index = null)
    {
        unit = Entity.Null;
        sheltered = false;

        var members = Math.Max(1, registry.MemberCount(household));
        var income = incomeOverride ?? finance.MonthlyIncome(household);

        // Single pass over the vacant set instead of building and sorting a full
        // candidate list per household (see TrySelectBest).
        if (TrySelectBest(income, members, includeShelter: false, requireAffordable: true,
                maxTier: null, excludeUnit, preferNeighbourhood: false, out var best, index) ||
            TrySelectBest(income, members, includeShelter: false, requireAffordable: false,
                maxTier: null, excludeUnit, preferNeighbourhood: false, out best, index))
        {
            unit = best.Unit;
            return true;
        }

        if (!includeShelter)
            return false;

        if (TrySelectBestShelter(income, members, excludeUnit, out var shelter, index))
        {
            unit = shelter.Unit;
            sheltered = true;
            return true;
        }

        return false;
    }

    public bool TryAssign(
        Entity household,
        Entity unit,
        Tenure tenure,
        long tick,
        Money? rentOverride = null,
        string reference = "housing.assign",
        bool resetArrears = true)
    {
        if (!world.IsAlive(household) || !world.Has<Household>(household))
            return false;
        if (!world.IsAlive(unit) || !world.Has<HousingUnit>(unit))
            return false;

        var currentUnit = registry.UnitOf(household);
        if (currentUnit != Entity.Null && currentUnit != unit)
            registry.MoveOut(currentUnit);

        registry.MoveIn(unit, household);

        var householdData = world.Get<Household>(household);
        householdData.Tenure = tenure;
        householdData.MonthlyRent = tenure == Tenure.Owner
            ? Money.Zero
            : rentOverride ?? MarketRent(unit);
        householdData.MoveInTick = tick;
        if (resetArrears)
        {
            householdData.ArrearsCycles = 0;
            householdData.RentArrears = Money.Zero;
            householdData.UtilityArrears = Money.Zero;
        }
        householdData.NoticeStage = 0;
        householdData.NoticeStartedTick = 0;
        householdData.CureDeadlineTick = 0;
        householdData.OverburdenMonths = 0;
        householdData.LastRentTick = tick;
        householdData.LastUtilityTick = tick;
        householdData.MemberCount = registry.MemberCount(household);
        world.Get<Household>(household) = householdData;

        var propertyOwner = world.Get<HousingUnit>(unit).Property;
        var landlord = world.IsAlive(propertyOwner) && world.Has<Property>(propertyOwner)
            ? registry.EffectiveOwner(unit)
            : Entity.Null;

        economy.Emit(new TenancyStarted(
            NetworkIdOf(household),
            NetworkIdOf(unit),
            NetworkIdOf(landlord),
            tenure.ToString(),
            householdData.MonthlyRent.Cents,
            tick,
            // P1d: the assignment zeroes the arrears only when the caller asked it to.
            ResetArrears: resetArrears));
        economy.Emit(new HouseholdRelocated(
            NetworkIdOf(household),
            NetworkIdOf(currentUnit),
            NetworkIdOf(unit),
            tick));

        if (reference == "housing.move")
            registry.Market.MovesThisYear++;

        return true;
    }

    public bool TryAssignBest(Entity household, long tick, Money? incomeOverride = null,
        HousingUnitIndex? index = null)
    {
        if (!TryFindBest(household, out var unit, out var sheltered, incomeOverride: incomeOverride, index: index))
        {
            economy.Emit(new HouseholdHomeless(NetworkIdOf(household), tick));
            return false;
        }

        return TryAssign(
            household,
            unit,
            sheltered ? Tenure.Sheltered : Tenure.Renter,
            tick,
            reference: "housing.assign");
    }

    public ulong NetworkIdOf(Entity entity) =>
        world.IsAlive(entity) && world.Has<Genelife.Components.Gen.NetworkId>(entity)
            ? world.Get<Genelife.Components.Gen.NetworkId>(entity).Value
            : 0UL;
}
