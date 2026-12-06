using Arch.Core;
using Arch.Core.Extensions;
using Genelife.Components.Company;
using Genelife.Components.Consumption;
using Genelife.Consumption;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Housing;
using Genelife.Messages.Events;
using Genelife.Values;

namespace Genelife.Application.Systems;

/// <summary>
/// Rent is posted <b>daily</b> (GLF-67) and utilities <b>monthly</b>. Runs after payroll so payday cash
/// exists before rent is due. Every payment is drawn from pooled household cash and credited to the actual
/// landlord or the municipality.
///
/// <para><b>A day is the posting period; a month is a quote.</b> The lease still says
/// <c>MonthlyRent</c> — that is the figure a player reads — but the ledger is charged
/// <c>MonthlyRent / DaysPerMonth</c> every day, so a session of a few in-game days contains several rent
/// postings instead of none. Utilities stay monthly on purpose: a utility bill is a <i>meter read</i>, and
/// prorating a read would invent usage. A month is no longer a step anything can be late on, so the
/// "months behind" count (<see cref="Household.ArrearsCycles"/>, which the eviction notices and the UI name)
/// is derived from <c>RentArrears / MonthlyRent</c> instead of counting missed postings — the promise to the
/// player ("a month behind") is unchanged while the cadence changed.</para>
/// </summary>
public class RentSystem : ISimulationSystem
{
    private readonly World world;
    private readonly EconomyContext economy;
    private readonly HousingRegistry registry;
    private readonly HouseholdFinanceService finance;
    private readonly int interval;

    public RentSystem(World world, EconomyContext economy, int? interval = null)
    {
        this.world = world;
        this.economy = economy;
        registry = economy.Housing;
        finance = new HouseholdFinanceService(world, economy);
        // Daily postings (GLF-67); pass an explicit interval only from a test that wants another cadence.
        this.interval = interval ?? Math.Max(1, economy.Clock.TicksPerDay);
    }

    public string Name => "Rent";
    public int Order => 511;
    public Cadence Cadence => new(interval);

    void ISimulationSystem.Update(in SimulationContext context) => Update(context.Tick, context.Time);

    public void Update(long tick) => Update(tick, economy.Clock);

    public void Update(long tick, SimulationClock clock)
    {
        // The market snapshot is a MONTHLY statistic; a daily rent run must not reset it every day.
        var monthBoundary = clock.IsMonthBoundary(tick);
        if (monthBoundary)
            registry.Market.ResetMonthly();
        var daysPerMonth = Math.Max(1, clock.DaysPerMonth);

        var households = new List<(Entity Entity, Household Household)>();
        var query = new QueryDescription().WithAll<Household>();
        world.Query(in query, (Entity entity, ref Household household) => households.Add((entity, household)));

        households.Sort((a, b) => a.Entity.Id.CompareTo(b.Entity.Id));

        foreach (var (entity, household) in households)
        {
            if (!world.IsAlive(entity))
                continue;

            var data = world.Get<Household>(entity);
            if (data.Tenure == Tenure.Dependent)
                continue;
            if (data.LastRentTick == tick)
                continue;

            var unit = data.Unit;
            if (unit == Entity.Null || !world.IsAlive(unit) || !world.Has<HousingUnit>(unit))
            {
                data.LastRentTick = tick;
                data.LastUtilityTick = tick;
                world.Get<Household>(entity) = data;
                continue;
            }

            var unitData = world.Get<HousingUnit>(unit);
            var occupants = registry.MemberCount(entity);
            var meter = world.Has<HouseholdMeter>(entity) ? world.Get<HouseholdMeter>(entity) : default;
            var hasMeter = world.Has<HouseholdMeter>(entity);
            var tariff = UtilityTariff.FromOptions(economy.UtilityOptions);
            var fullUtilityDue = hasMeter
                ? tariff.WaterBill(meter.WaterUsage) + tariff.ElectricityBill(meter.ElectricityUsage)
                : HousingCostPolicy.UtilityBill(
                    unitData.Tier,
                    occupants,
                    unitData.Capacity,
                    clock.MonthOfYear(tick),
                    unitData.Condition);
            var subsidy = fullUtilityDue.Multiply(
                Math.Clamp(economy.UtilityOptions.SubsidyBasisPoints, 0, 10_000) / 10_000m);
            // Utilities are metered monthly: a bill is a READ, so it is posted once a month and not
            // prorated. Rent is the recurring charge, and it is posted daily at 1/DaysPerMonth of the
            // lease figure (GLF-67).
            var utilityDue = monthBoundary && data.LastUtilityTick != tick ? fullUtilityDue - subsidy : Money.Zero;
            var monthlyRent = data.Tenure == Tenure.Owner
                ? Money.Zero
                : data.Tenure == Tenure.Sheltered
                    ? HousingCostPolicy.ShelterFee(unitData.Tier)
                    : data.MonthlyRent;
            var rentDue = monthlyRent.IsZero
                ? Money.Zero
                : monthlyRent.Multiply(1m / daysPerMonth);

            var landlord = registry.EffectiveOwner(unit);
            // P1c: the leg names the wallet that receives the rent — the landlord household's HEAD —
            // because CreditLandlord credits that head's wallet and no other ledger leg records it. The
            // credit and the debit are unchanged; only the recipient id the leg carries is the real one.
            var landlordNetworkId = finance.PayeeNetworkId(landlord);

            var rentPaid = PayRent(tick, entity, rentDue, landlord, landlordNetworkId, "rent.current");
            var utilityPaid = utilityDue.IsPositive ? PayUtility(tick, entity, utilityDue) : Money.Zero;

            data = world.Get<Household>(entity);

            if (rentDue.IsPositive)
            {
                if (rentPaid >= rentDue)
                {
                    if (data.RentArrears.IsPositive)
                        data.RentArrears = ClearArrears(tick, entity, data.RentArrears, landlord, landlordNetworkId);
                    if (data.RentArrears.IsZero && data.ArrearsCycles > 0)
                    {
                        data.ArrearsCycles = 0;
                        data.NoticeStage = 0;
                        data.NoticeStartedTick = 0;
                        data.CureDeadlineTick = 0;
                        economy.Emit(new RentArrearsCleared(NetworkIdOf(entity), tick));
                    }
                }
                else
                {
                    var missed = rentDue - rentPaid;
                    data.RentArrears += missed;
                    // Daily postings: "months behind" is a STATE derived from the arrears, not a count of
                    // missed steps. The eviction notices and the UI keep naming months.
                    var monthsBehind = data.MonthlyRent.IsPositive
                        ? (int)(data.RentArrears.Cents / data.MonthlyRent.Cents)
                        : 0;
                    data.ArrearsCycles = Math.Max(data.ArrearsCycles, monthsBehind);
                    if (data.ArrearsCycles == 2)
                    {
                        var fee = HousingCostPolicy.LateFee(data.MonthlyRent);
                        data.RentArrears += fee;
                        economy.Emit(new LateFeeApplied(NetworkIdOf(entity), fee.Cents, data.ArrearsCycles, tick));
                    }
                    economy.Emit(new RentMissed(
                        NetworkIdOf(entity),
                        NetworkIdOf(unit),
                        rentDue.Cents,
                        rentPaid.Cents,
                        data.ArrearsCycles,
                        tick));
                }

                // P1d: the payment fact is emitted here, not inside PayRent, because it states the arrears the
                // posting left — and those are only known once the arrears have been settled for the posting
                // (fully, or as far as pooled cash reached).
                if (rentPaid.IsPositive)
                {
                    economy.Emit(new RentPaid(
                        NetworkIdOf(entity),
                        NetworkIdOf(unit),
                        landlordNetworkId,
                        rentPaid.Cents,
                        tick,
                        data.RentArrears.Cents));
                }
            }

            if (utilityDue.IsPositive)
            {
                if (utilityPaid >= utilityDue)
                {
                    if (data.UtilityArrears.IsPositive)
                        data.UtilityArrears = ClearUtilityArrears(tick, entity, data.UtilityArrears);
                    if (hasMeter && world.Has<HouseholdMeter>(entity))
                    {
                        meter.Arrears = data.UtilityArrears;
                        meter.ConsecutivePoorMonths = 0;
                        meter.WaterLevel = ServiceLevel.Full;
                        meter.ElectricityLevel = ServiceLevel.Full;
                        world.Get<HouseholdMeter>(entity) = meter;
                    }
                    data.NoUtilities = data.UtilityArrears.IsPositive;
                    economy.Emit(new UtilityBillPaid(
                        NetworkIdOf(entity),
                        NetworkIdOf(unit),
                        utilityPaid.Cents,
                        tick,
                        data.UtilityArrears.Cents));
                }
                else
                {
                    var missed = utilityDue - utilityPaid;
                    data.UtilityArrears = data.UtilityArrears + missed;
                    data.NoUtilities = true;
                    if (hasMeter && world.Has<HouseholdMeter>(entity))
                    {
                        meter.Arrears = data.UtilityArrears;
                        meter.ConsecutivePoorMonths = meter.ConsecutivePoorMonths + 1;
                        world.Get<HouseholdMeter>(entity) = meter;
                    }
                    economy.Emit(new UtilityArrearsRecorded(
                        NetworkIdOf(entity),
                        utilityDue.Cents,
                        utilityPaid.Cents,
                        data.UtilityArrears.Cents,
                        tick));
                }
            }

            data.LastRentTick = tick;
            data.LastUtilityTick = tick;
            data.MemberCount = occupants;
            world.Get<Household>(entity) = data;
        }

    }

    private Money PayRent(
        long tick,
        Entity household,
        Money due,
        Entity landlord,
        ulong landlordNetworkId,
        string reference)
    {
        if (!due.IsPositive)
            return Money.Zero;

        finance.TryDebit(household, due, LedgerKind.RentPaid, tick, landlordNetworkId, reference, out var shortfall);
        var paid = due - shortfall;
        if (paid.IsPositive)
        {
            CreditLandlord(landlord, paid, tick);
            registry.Market.RentCollectedThisMonth += paid;
            registry.Market.RentCollectedThisYear += paid;
            // The RentPaid fact is emitted by the caller once the arrears debit has run (P1d): it states the
            // arrears the posting left, which are not known here yet.
        }
        return paid;
    }

    private Money PayUtility(long tick, Entity household, Money due)
    {
        if (!due.IsPositive)
            return Money.Zero;

        finance.TryDebit(
            household,
            due,
            LedgerKind.UtilityPaid,
            tick,
            EconomyAccountIds.Government,
            "rent.utility",
            out var shortfall);
        var paid = due - shortfall;
        economy.Government.Balance += paid;
        registry.Market.UtilityCollectedThisMonth += paid;
        registry.Market.UtilityCollectedThisYear += paid;
        return paid;
    }

    private Money ClearArrears(
        long tick,
        Entity household,
        Money arrears,
        Entity landlord,
        ulong landlordNetworkId)
    {
        finance.TryDebit(
            household,
            arrears,
            LedgerKind.RentArrears,
            tick,
            landlordNetworkId,
            "rent.arrears",
            out var shortfall);
        var paid = arrears - shortfall;
        if (paid.IsPositive)
        {
            CreditLandlord(landlord, paid, tick);
            registry.Market.RentCollectedThisMonth += paid;
            registry.Market.RentCollectedThisYear += paid;
        }
        return shortfall;
    }

    private Money ClearUtilityArrears(long tick, Entity household, Money arrears)
    {
        finance.TryDebit(
            household,
            arrears,
            LedgerKind.UtilityPaid,
            tick,
            EconomyAccountIds.Government,
            "rent.utility-arrears",
            out var shortfall);
        var paid = arrears - shortfall;
        economy.Government.Balance += paid;
        registry.Market.UtilityCollectedThisMonth += paid;
        registry.Market.UtilityCollectedThisYear += paid;
        return shortfall;
    }

    private void CreditLandlord(Entity landlord, Money amount, long tick)
    {
        if (!amount.IsPositive)
            return;

        if (landlord == Entity.Null)
        {
            economy.Government.Balance += amount;
            return;
        }

        if (world.IsAlive(landlord) && world.Has<CompanyName>(landlord))
        {
            economy.Accounts.ApplySettlement(landlord, amount, tick, revenue: true);
            economy.RevenueThisYear += amount;
            return;
        }

        if (world.IsAlive(landlord) && world.Has<Household>(landlord))
        {
            var head = finance.Head(landlord);
            if (head != Entity.Null && world.IsAlive(head))
            {
                if (!world.Has<Wallet>(head))
                    world.Add(head, new Wallet(Money.Zero));
                ref var wallet = ref world.Get<Wallet>(head);
                wallet.Balance += amount;
            }
            return;
        }

        economy.Government.Balance += amount;
    }

    private ulong NetworkIdOf(Entity entity) =>
        world.IsAlive(entity) && world.Has<NetworkId>(entity)
            ? world.Get<NetworkId>(entity).Value
            : 0UL;
}
