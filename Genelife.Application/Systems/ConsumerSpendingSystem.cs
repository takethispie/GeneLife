using Arch.Core;
using Arch.Core.Extensions;
using Genelife.Components.Company;
using Genelife.Components.Employment;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Components.Consumption;
using Genelife.Components.Housing;
using Genelife.Components.Player;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Family;
using Genelife.Messages.Events;
using Genelife.Values;

namespace Genelife.Application.Systems;

/// <summary>
/// Monthly needs-driven consumer spending. Cash is debited only when a company
/// can supply the category; otherwise unmet demand is recorded and no money is
/// destroyed. Food and hygiene are protected before discretionary categories.
/// </summary>
public class ConsumerSpendingSystem : ISimulationSystem
{
    private readonly World world;
    private readonly EconomyContext economy;
    private readonly QueryDescription genosQuery;
    private readonly int interval;

    public ConsumerSpendingSystem(World world, EconomyContext economy, int? interval = null)
    {
        this.world = world;
        this.economy = economy;
        this.interval = interval ?? economy.Clock.TicksPerMonth;
        genosQuery = new QueryDescription().WithAll<GenName, Wallet>().WithNone<Components.Gen.Dead>();
    }

    public string Name => "ConsumerSpending";
    public int Order => 506;
    public Cadence Cadence => new(interval <= 0 ? 1 : interval);

    void ISimulationSystem.Update(in SimulationContext context) => Update(context.Tick);

    public void Update(long tick)
    {
        var suppliers = CollectSuppliers();
        if (suppliers.Count == 0)
        {
            RecordUnmetForEveryone(tick);
            return;
        }

        var random = economy.Random.For("revenue.attribution");
        var spenders = new List<Entity>();
        world.Query(in genosQuery, (Entity entity, ref GenName _, ref Wallet _) => spenders.Add(entity));

        var totalSpent = Money.Zero;
        var totalUnmet = Money.Zero;
        var households = 0;
        foreach (var entity in spenders)
        {
            if (!world.IsAlive(entity))
                continue;

            var (spent, unmet) = Spend(tick, entity, suppliers, random);
            totalSpent += spent;
            totalUnmet += unmet;
            households++;
        }

        if (households > 0)
        {
            economy.Emit(new ConsumerSpendingBatchCompleted(
                households,
                totalSpent.Cents,
                totalUnmet.Cents,
                tick));
        }
    }

    private (Money Spent, Money Unmet) Spend(long tick, Entity genos, SupplierPool suppliers, Random random)
    {
        var payer = PayerFor(genos);
        ref var wallet = ref world.Get<Wallet>(payer);
        var state = world.Has<ConsumptionState>(genos)
            ? world.Get<ConsumptionState>(genos)
            : new ConsumptionState();

        state.StartMonth();

        var options = economy.Options;
        var budget = economy.MonthlyConsumptionBudget;

        // Savings above the emergency floor are spendable. Without this, a
        // household can accumulate years of savings while consumption stays
        // liquidity-constrained to the wallet balance.
        ExplicitlyWithdrawForConsumption(tick, payer, budget);

        var cash = wallet.Balance;
        var available = cash.Min(budget);
        var spent = Money.Zero;
        var unmet = Money.Zero;

        var requiredTarget = budget.Multiply(options.FoodShare + options.HygieneShare);
        var requiredBudget = available.Min(requiredTarget);

        // Split the essential budget proportionally between food and hygiene.
        // Giving food its full share first starved hygiene completely whenever the
        // household had less than the food share available: the hygiene purchase
        // flag stayed false for the month and blocked showering. The remainder is
        // still protected before the discretionary categories.
        var essentialShare = options.FoodShare + options.HygieneShare;
        var foodRatio = essentialShare <= 0m ? 0m : options.FoodShare / essentialShare;
        var foodBudget = requiredBudget.Multiply(foodRatio);
        var hygieneBudget = requiredBudget - foodBudget;

        spent += Buy("Food", foodBudget, genos, payer, suppliers, random, ref state, ref unmet, tick);
        spent += Buy("Hygiene", hygieneBudget, genos, payer, suppliers, random, ref state, ref unmet, tick);

        // Housing is a prior claim on the same monthly cash: RentSystem (Order 511)
        // takes rent from whatever this pass leaves behind, so discretionary
        // categories must not spend the rent obligation first. Food and hygiene
        // stay protected above.
        //
        // Rent is not consumption, though, so the pool the discretionary shares draw
        // on is what the household can still afford after the protected essentials and
        // the rent prior claim — capped by the declared shares — not what is left of
        // the monthly budget after rent. Subtracting rent from the budget made
        // essentials + rent exceed the budget for every tier above Shelter (Basic rent
        // ~$120 against $230 - $138 = $92 of budget), so the discretionary pool, and
        // with it the Health purchase that drives HealthSystem's only positive care
        // term, was structurally empty regardless of income or wealth: the +1.5 care
        // term could only fire below Shelter-tier rent
        // (docs/research/population-continuity-decision.md §3).
        var rent = RentObligation(payer);
        var leisureTarget = budget.Multiply(options.LeisureShare);
        var healthTarget = budget.Multiply(options.HealthShare);
        var durableTarget = budget.Multiply(options.DurableShare);
        var discretionaryTarget = leisureTarget + healthTarget + durableTarget;
        var remaining = (cash - requiredBudget - rent).Max(Money.Zero).Min(discretionaryTarget);
        if (remaining.IsPositive)
        {
            Money leisureBudget;
            Money healthBudget;
            Money durableBudget;
            if (remaining >= discretionaryTarget)
            {
                // The pool covers every declared share: give each its full share and
                // let Durable take the remainder.
                leisureBudget = leisureTarget;
                healthBudget = healthTarget;
                durableBudget = remaining - leisureBudget - healthBudget;
            }
            else
            {
                // The pool is smaller than the declared shares. Taking Leisure to its
                // full share first starved Health completely: the +1.5 care term in
                // HealthSystem could only fire when rent left more than the Leisure
                // share (rent < 46), so it was dead for every tier above Shelter
                // (docs/research/population-continuity-decision.md §3). Spread the
                // pool proportionally across the three declared shares instead, so
                // Health is funded whenever the household has any discretionary pool
                // at all. Durable absorbs the rounding remainder, so the three
                // budgets always sum to the pool exactly.
                var pool = remaining.Cents;
                var target = discretionaryTarget.Cents;
                leisureBudget = Money.FromCents(pool * leisureTarget.Cents / target);
                healthBudget = Money.FromCents(pool * healthTarget.Cents / target);
                durableBudget = remaining - leisureBudget - healthBudget;
            }

            spent += Buy("Leisure", leisureBudget, genos, payer, suppliers, random, ref state, ref unmet, tick);
            spent += Buy("Health", healthBudget, genos, payer, suppliers, random, ref state, ref unmet, tick);
            spent += Buy("Durable", durableBudget, genos, payer, suppliers, random, ref state, ref unmet, tick);
        }

        if (available < budget)
            unmet += budget - available;

        economy.ConsumptionThisYear += spent;

        state.LastCycleSpent = spent;
        state.LifetimeSpent += spent;
        state.UnmetDemand += unmet;
        state.LastSpendTick = tick;

        if (world.Has<ConsumptionState>(genos))
            world.Get<ConsumptionState>(genos) = state;
        else
            world.Add(genos, state);

        // P1c: the genos's consumption standing. No fact states it — PurchaseBooked is declared but never
        // emitted, and the batch events are household/world aggregates — and the loader rebuilds
        // ConsumptionState from it.
        economy.Emit(new ConsumptionRecorded(
            CompanyAccountService.NetworkIdOf(world, genos),
            state.UnmetDemand.Cents,
            state.LastCycleSpent.Cents,
            state.LifetimeSpent.Cents,
            tick));

        return (spent, unmet);
    }

    private Entity PayerFor(Entity genos)
    {
        var designated = DesignatedPayer(genos);
        if (world.Has<Wallet>(designated) && world.Get<Wallet>(designated).Balance.IsPositive)
            return designated;

        // Households share cash. A genos whose own wallet has just been emptied by rent
        // or a utility bill is still fed by the household, so fall back to the richest
        // solvent member rather than recording unmet demand for a household that can pay.
        var household = LifeSystemHelpers.HouseholdOf(world, economy, genos);
        if (household == Entity.Null)
            return designated;

        var solvent = Entity.Null;
        var best = Money.Zero;
        foreach (var member in economy.Housing.GetMembers(household))
        {
            if (!world.IsAlive(member) || !world.Has<Wallet>(member))
                continue;

            var balance = world.Get<Wallet>(member).Balance;
            if (balance.IsPositive && balance > best)
            {
                solvent = member;
                best = balance;
            }
        }

        return solvent != Entity.Null ? solvent : designated;
    }

    /// <summary>
    /// Who is supposed to pay before any household pooling is considered: the genos
    /// itself, or its guardian when it is a dependent child.
    /// </summary>
    private Entity DesignatedPayer(Entity genos)
    {
        if (!ChildhoodPolicy.IsDependentChild(world, genos, economy.Life.Policy))
            return genos;

        var guardian = ChildhoodPolicy.GuardianOf(world, economy, genos);
        return guardian != Entity.Null && world.IsAlive(guardian) && world.Has<Wallet>(guardian)
            ? guardian
            : genos;
    }

    private void ExplicitlyWithdrawForConsumption(long tick, Entity genos, Money budget)
    {
        if (!world.Has<SavingsAccount>(genos))
            return;

        ref var wallet = ref world.Get<Wallet>(genos);
        if (wallet.Balance >= budget)
            return;

        ref var savings = ref world.Get<SavingsAccount>(genos);
        var floor = economy.Options.SavingsBuffer;
        var drawable = savings.Balance - floor;
        if (!drawable.IsPositive)
            return;

        var withdraw = (budget - wallet.Balance).Min(drawable);
        if (!withdraw.IsPositive)
            return;

        savings.Balance -= withdraw;
        savings.LifetimeWithdrawn += withdraw;
        wallet.Balance += withdraw;
        var networkId = CompanyAccountService.NetworkIdOf(world, genos);
        economy.Ledger.Record(
            Guid.NewGuid(),
            tick,
            LedgerKind.SavingsWithdrawal,
            networkId,
            networkId,
            withdraw,
            "savings.consumption");
        economy.Emit(new SavingsWithdrawn(networkId, withdraw.Cents, tick));
    }

    /// <summary>
    /// The household's monthly rent, which RentSystem takes later in the tick.
    /// Discretionary consumption must not spend it first.
    /// </summary>
    private Money RentObligation(Entity payer)
    {
        var household = LifeSystemHelpers.HouseholdOf(world, economy, payer);
        if (household == Entity.Null || !world.IsAlive(household) || !world.Has<Household>(household))
            return Money.Zero;

        var data = world.Get<Household>(household);
        return data.Tenure == Tenure.Renter ? data.MonthlyRent : Money.Zero;
    }

    private Money Buy(
        string category,
        Money budget,
        Entity genos,
        Entity payer,
        SupplierPool suppliers,
        Random random,
        ref ConsumptionState state,
        ref Money unmet,
        long tick)
    {
        if (!budget.IsPositive)
            return Money.Zero;

        var supplier = ChooseSupplier(suppliers, random);
        if (supplier is null)
        {
            unmet += budget;
            return Money.Zero;
        }

        ref var wallet = ref world.Get<Wallet>(payer);
        var amount = budget.Min(wallet.Balance);
        if (!amount.IsPositive)
            return Money.Zero;

        wallet.Balance -= amount;
        economy.BookRevenue(
            supplier.Company,
            category,
            CompanyAccountService.NetworkIdOf(world, payer),
            amount,
            tick);

        switch (category)
        {
            case "Food": state.FoodPurchased = true; break;
            case "Hygiene": state.HygienePurchased = true; break;
            case "Leisure": state.LeisurePurchased = true; break;
            case "Health": state.HealthPurchased = true; break;
            case "Durable": state.DurablePurchased = true; break;
        }

        return amount;
    }

    private void RecordUnmetForEveryone(long tick)
    {
        var budget = economy.MonthlyConsumptionBudget;
        var genoses = new List<Entity>();
        world.Query(in genosQuery, (Entity entity, ref GenName _, ref Wallet _) => genoses.Add(entity));

        var total = Money.Zero;
        foreach (var entity in genoses)
        {
            if (!world.IsAlive(entity))
                continue;

            var state = world.Has<ConsumptionState>(entity)
                ? world.Get<ConsumptionState>(entity)
                : new ConsumptionState();
            state.StartMonth();
            state.LastCycleSpent = Money.Zero;
            state.UnmetDemand += budget;
            state.LastSpendTick = tick;

            if (world.Has<ConsumptionState>(entity))
                world.Get<ConsumptionState>(entity) = state;
            else
                world.Add(entity, state);

            total += budget;

            economy.Emit(new ConsumptionRecorded(
                CompanyAccountService.NetworkIdOf(world, entity),
                state.UnmetDemand.Cents,
                state.LastCycleSpent.Cents,
                state.LifetimeSpent.Cents,
                tick));
        }

        if (genoses.Count > 0)
        {
            economy.Emit(new UnmetDemandRecorded(
                genoses.Count,
                total.Cents,
                tick));
        }
    }

    private SupplierPool CollectSuppliers()
    {
        var capacityByCompany = new Dictionary<Entity, int>();
        var officeQuery = new QueryDescription().WithAll<Office>();
        world.Query(in officeQuery, (ref Office office) =>
        {
            if (office.IsClosed)
                return;
            capacityByCompany.TryGetValue(office.Company, out var current);
            capacityByCompany[office.Company] = current + office.Capacity;
        });

        var suppliers = new List<Supplier>();
        var companyQuery = new QueryDescription().WithAll<CompanyName>();
        world.Query(in companyQuery, (Entity entity, ref CompanyName _) =>
        {
            if (!world.IsAlive(entity))
                return;

            var employees = economy.Employment.CountEmployees(entity);
            capacityByCompany.TryGetValue(entity, out var capacity);
            var weight = 1 + employees * 7 + capacity * 3;
            suppliers.Add(new Supplier(
                entity,
                CompanyAccountService.NetworkIdOf(world, entity),
                weight,
                employees,
                capacity));
        });

        return BuildPool(suppliers);
    }

    /// <summary>
    /// Freezes the supplier weights into a prefix-sum array once per pass. Every
    /// purchase then binary-searches that array instead of walking the whole
    /// supplier list twice, which had made the monthly pass
    /// O(households x categories x suppliers). The drawn supplier is exactly the
    /// one the linear scan returned - the first whose cumulative weight exceeds
    /// the roll - and <c>random.Next(total)</c> is still consumed once per
    /// purchase with the same total, so the produced purchase set is unchanged.
    /// </summary>
    private static SupplierPool BuildPool(List<Supplier> suppliers)
    {
        var cumulative = new int[suppliers.Count];
        var running = 0;
        for (var i = 0; i < suppliers.Count; i++)
        {
            running += suppliers[i].Weight;
            cumulative[i] = running;
        }

        return new SupplierPool(suppliers, cumulative, running);
    }

    private static Supplier? ChooseSupplier(SupplierPool pool, Random random)
    {
        if (pool.Total <= 0)
            return null;

        var roll = random.Next(pool.Total);

        // First supplier whose cumulative weight exceeds the roll: the same
        // supplier the linear scan returned.
        var low = 0;
        var high = pool.Cumulative.Length - 1;
        while (low < high)
        {
            var mid = low + ((high - low) >> 1);
            if (pool.Cumulative[mid] > roll)
                high = mid;
            else
                low = mid + 1;
        }

        return pool.Suppliers[low];
    }

    private sealed record Supplier(Entity Company, ulong NetworkId, int Weight, int Employees, int Capacity);

    /// <summary>
    /// The supplier list with its prefix-sum weight index, built once per pass so
    /// each purchase draw costs O(log suppliers) instead of O(suppliers).
    /// </summary>
    private readonly record struct SupplierPool(List<Supplier> Suppliers, int[] Cumulative, int Total)
    {
        public int Count => Suppliers.Count;
    }
}
