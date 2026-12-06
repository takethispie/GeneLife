using System.Diagnostics;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Arch.Core;
using Arch.Core.Extensions;
using Genelife.Api.Appearance;
using Genelife.Api.Consumption;
using Genelife.Application.Causes;
using Genelife.Api.DTOs;
using Genelife.Api.Social;
using Genelife.Appearance;
using Genelife.Api.Persistence;
using Genelife.Api.Snapshots;
using Genelife.Api.Commands;
using Genelife.Api.Repositories;
using Genelife.Components.Company;
using Genelife.Components.Consumption;
using Genelife.Consumption;
using Genelife.Components.Employment;
using Genelife.Components.Family;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Life;
using Genelife.Components.Map;
using Genelife.Components.Player;
using Genelife.Components.Social;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Family;
using Genelife.Housing;
using Genelife.Life;
using Genelife.Map;
using Genelife.Map.Store;
using Genelife.Map.Store.Commands;
using Genelife.Messages.Events;
using Genelife.Player;
using Genelife.Social;
using Genelife.Application.Systems;
using Genelife.Values;
using Microsoft.Extensions.Logging;

namespace Genelife.Api.Services;

/// <summary>
/// The economy and consumption read models: the economy status, the recent
/// ledger, the fiscal roll-up, the yearly metric history and the consumption pages.
/// <para>
/// Assumes the caller holds the engine lock: every member is invoked from a
/// <c>SimulationEngine</c> lock scope, and this class never takes the lock itself.
/// </para>
/// </summary>
internal sealed class EconomyQueries
{
    private readonly SimulationEngine engine;

    public EconomyQueries(SimulationEngine engine) => this.engine = engine;

    private EconomyContext? economy => engine.EconomyUnlocked;
    private World? world => engine.WorldUnlocked;
    private SimulationClock clock => engine.ClockState;
    private long tick => engine.TickUnlocked;
    private NetworkIdRegistry networkIds => engine.NetworkIdsUnlocked;

    private static ulong GetNetworkId(World world, Entity entity) => SimulationEngine.GetNetworkId(world, entity);

    public EconomyStatus BuildEconomyStatus()
    {
        return BuildEconomyStatusLocked();
    }

    /// <summary>
    /// The <see cref="BuildEconomyStatus"/> body for a caller that already holds the world: the
    /// read-locked <c>/api/data</c> build cannot upgrade a read lock to a write lock.
    /// </summary>
    public EconomyStatus BuildEconomyStatusLocked()
    {
        if (economy is null)
            return new EconomyStatus();

        var latest = economy.MetricHistory.Count > 0 ? economy.MetricHistory[^1] : null;
        var previous = economy.MetricHistory.Count > 1 ? economy.MetricHistory[^2] : null;
        var health = EconomyHealth.Evaluate(latest, previous);
        var supply = economy.GetMoneySupplyBreakdown();

        return new EconomyStatus
        {
            HouseholdCash = supply.HouseholdCash.Units,
            HouseholdSavings = supply.HouseholdSavings.Units,
            CompanyCash = supply.CompanyCash.Units,
            CompanyDebt = economy.Loans.TotalOutstanding().Units,
            PensionFund = supply.Pension.Units,
            GovernmentFund = supply.Government.Units,
            BankFunds = supply.Bank.Units,
            TotalMoneySupply = supply.Total.Units,
            Arrears = economy.TotalArrears().Units,
            WagesPaidThisYear = economy.WagesPaidThisYear.Units,
            RevenueThisYear = economy.RevenueThisYear.Units,
            TaxThisYear = economy.TaxThisYear.Units,
            BasicIncomeThisYear = economy.BasicIncomeThisYear.Units,
            UnemploymentRate = latest?.UnemploymentRate ?? 0m,
            VacancyRate = latest?.VacancyRate ?? 0m,
            WageShare = economy.RevenueThisYear.IsPositive
                ? economy.WagesPaidThisYear.Cents / (decimal)economy.RevenueThisYear.Cents
                : 0m,
            Year = clock.YearOf(tick),
            Month = clock.MonthOfYear(tick),
            Health = health.Select(check => new EconomyHealthCheckStatus
            {
                Name = check.Name,
                Level = check.Level.ToString(),
                Detail = check.Detail
            }).ToList()
        };
    }

    public List<LedgerEntryStatus> BuildRecentLedger(
        int take = 200,
        ulong? entityId = null,
        string? kind = null)
    {
        if (economy is null)
            return new List<LedgerEntryStatus>();

        LedgerKind? parsedKind = Enum.TryParse<LedgerKind>(kind, ignoreCase: true, out var parsed)
            ? parsed
            : null;

        return economy.Ledger.Recent(take, entityId, parsedKind)
            .Select(entry => new LedgerEntryStatus
            {
                TransactionId = entry.TransactionId,
                Tick = entry.Tick,
                Kind = entry.Kind.ToString(),
                FromNetworkId = entry.FromNetworkId,
                ToNetworkId = entry.ToNetworkId,
                Amount = entry.Amount.Units,
                Reference = entry.Reference,
                Memo = entry.Memo
            })
            .ToList();
    }

    public FiscalStatus BuildFiscalStatus()
    {
        if (economy is null)
            return new FiscalStatus();

        return new FiscalStatus
        {
            GovernmentBalance = economy.Government.Balance.Units,
            IncomeTaxCollected = economy.Government.IncomeTaxCollected.Units,
            CorporateTaxCollected = economy.Government.CorporateTaxCollected.Units,
            BenefitsPaid = economy.Government.BenefitsPaid.Units,
            OfficeCostsCollected = economy.Government.OfficeCostsCollected.Units,
            PensionBalance = economy.Pension.Balance.Units,
            PensionContributions = economy.Pension.ContributionsThisCycle.Units,
            BankBalance = economy.Bank.Balance.Units,
            BankInterestPool = economy.Bank.InterestPool.Units,
            TotalLoanOutstanding = economy.Loans.TotalOutstanding().Units
        };
    }

    public List<EconomySnapshotStatus> BuildMetricHistory(int years = 20)
    {
        if (economy is null)
            return new List<EconomySnapshotStatus>();

        return economy.MetricHistory
            .TakeLast(Math.Max(1, years))
            .Select(snapshot => new EconomySnapshotStatus
            {
                Tick = snapshot.Tick,
                Year = snapshot.Year,
                HouseholdCash = snapshot.HouseholdCash.Units,
                HouseholdSavings = snapshot.HouseholdSavings.Units,
                CompanyCash = snapshot.CompanyCash.Units,
                CompanyDebt = snapshot.CompanyDebt.Units,
                PensionFund = snapshot.PensionFund.Units,
                GovernmentFund = snapshot.GovernmentFund.Units,
                TotalMoneySupply = snapshot.TotalMoneySupply.Units,
                WagesPaid = snapshot.WagesPaidThisYear.Units,
                Revenue = snapshot.RevenueThisYear.Units,
                Tax = snapshot.TaxThisYear.Units,
                Arrears = snapshot.Arrears.Units,
                UnemploymentRate = snapshot.UnemploymentRate,
                VacancyRate = snapshot.VacancyRate,
                WageShare = snapshot.WageShare,
                Gini = snapshot.Gini,
                BankruptCompanies = snapshot.BankruptCompanies
            })
            .ToList();
    }

    public ConsumptionOverviewStatus BuildConsumptionOverview()
    {
        if (world is null || economy is null)
            return new ConsumptionOverviewStatus(
                Array.Empty<UtilityNetworkStatus>(), 0, 0, 0, 0, 0, 0,
                Array.Empty<NutritionBucketStatus>(), 0, GroceryCatalog.Version);

        var networks = new List<UtilityNetworkStatus>();
        world.Query(in new QueryDescription().WithAll<UtilityNetwork>(),
            (Entity entity, ref UtilityNetwork _) =>
                networks.Add(ConsumptionReadModel.Network(world, entity)));
        networks.Sort((a, b) => string.Compare(a.Service, b.Service, StringComparison.Ordinal));

        var households = 0;
        var cutoff = 0;
        var reduced = 0;
        world.Query(in new QueryDescription().WithAll<Household, HouseholdMeter>(),
            (ref Household _, ref HouseholdMeter meter) =>
            {
                households++;
                if (meter.WaterLevel == ServiceLevel.CutOff || meter.ElectricityLevel == ServiceLevel.CutOff) cutoff++;
                else if (meter.WaterLevel == ServiceLevel.Reduced || meter.ElectricityLevel == ServiceLevel.Reduced) reduced++;
            });

        var stores = new HashSet<Entity>();
        var stockUnits = 0;
        world.Query(in new QueryDescription().WithAll<StoreInventory, StoreStockLink>(),
            (ref StoreInventory inventory, ref StoreStockLink link) =>
            {
                stores.Add(link.Store);
                stockUnits += Math.Max(0, inventory.Stock);
            });

        var healthy = 0;
        var poor = 0;
        var critical = 0;
        world.Query(in new QueryDescription().WithAll<NutritionState>(),
            (ref NutritionState nutrition) =>
            {
                if (nutrition.Balance > 20) healthy++;
                else if (nutrition.Balance < 0) critical++;
                else poor++;
            });

        var buckets = new List<NutritionBucketStatus>
        {
            new("balanced", healthy),
            new("marginal", poor),
            new("poor", critical)
        };

        return new ConsumptionOverviewStatus(
            networks,
            households,
            cutoff,
            reduced,
            stores.Count,
            stockUnits,
            0,
            buckets,
            critical,
            GroceryCatalog.Version);
    }

    public IReadOnlyList<UtilityNetworkStatus> BuildConsumptionNetworks()
    {
        if (world is null)
            return Array.Empty<UtilityNetworkStatus>();
        var rows = new List<UtilityNetworkStatus>();
        world.Query(in new QueryDescription().WithAll<UtilityNetwork>(),
            (Entity entity, ref UtilityNetwork _) => rows.Add(ConsumptionReadModel.Network(world, entity)));
        rows.Sort((a, b) => string.Compare(a.Service, b.Service, StringComparison.Ordinal));
        return rows;
    }

    public ConsumptionHouseholdPage BuildConsumptionHouseholds(
        int take = 100,
        int skip = 0,
        string? level = null)
    {
        if (world is null || economy is null)
            return new ConsumptionHouseholdPage(Array.Empty<ConsumptionHouseholdStatus>(), 0);

        take = Math.Clamp(take, 1, 500);
        skip = Math.Max(0, skip);
        var rows = new List<ConsumptionHouseholdStatus>();
        world.Query(in new QueryDescription().WithAll<Household>(),
            (Entity entity, ref Household household) =>
            {
                var meter = world.Has<HouseholdMeter>(entity) ? world.Get<HouseholdMeter>(entity) : default;
                if (!string.IsNullOrWhiteSpace(level) &&
                    !string.Equals(level, "all", StringComparison.OrdinalIgnoreCase))
                {
                    var matches = level.Trim().ToLowerInvariant() switch
                    {
                        "cutoff" => meter.WaterLevel == ServiceLevel.CutOff || meter.ElectricityLevel == ServiceLevel.CutOff,
                        "reduced" => meter.WaterLevel == ServiceLevel.Reduced || meter.ElectricityLevel == ServiceLevel.Reduced,
                        "full" => meter.WaterLevel == ServiceLevel.Full && meter.ElectricityLevel == ServiceLevel.Full,
                        "arrears" => meter.Arrears.IsPositive || household.RentArrears.IsPositive,
                        _ => true
                    };
                    if (!matches) return;
                }
                rows.Add(ConsumptionReadModel.Household(
                    world,
                    entity,
                    household.Unit,
                    economy.Housing.MemberCount(entity)));
            });
        rows.Sort((a, b) => b.ArrearsCents.CompareTo(a.ArrearsCents));
        return new ConsumptionHouseholdPage(rows.Skip(skip).Take(take).ToList(), rows.Count);
    }

    public ConsumptionStorePage BuildConsumptionStores(int take = 100, int skip = 0)
    {
        if (world is null)
            return new ConsumptionStorePage(Array.Empty<ConsumptionStoreStatus>(), 0);

        var stores = new Dictionary<Entity, List<StoreItemStatus>>();
        world.Query(in new QueryDescription().WithAll<StoreInventory, StoreStockLink>(),
            (ref StoreInventory inventory, ref StoreStockLink link) =>
            {
                if (!stores.TryGetValue(link.Store, out var items))
                {
                    items = new List<StoreItemStatus>();
                    stores[link.Store] = items;
                }
                var item = inventory.ItemIndex >= 0 && inventory.ItemIndex < GroceryCatalog.Items.Count
                    ? GroceryCatalog.Items[inventory.ItemIndex].Id
                    : $"item-{inventory.ItemIndex}";
                items.Add(new StoreItemStatus(
                    inventory.ItemIndex,
                    item,
                    inventory.Stock,
                    inventory.CurrentPrice.Cents,
                    inventory.LastRestockTick));
            });

        var rows = stores
            .OrderBy(pair => GetNetworkId(world, pair.Key))
            .Select(pair => new ConsumptionStoreStatus(
                GetNetworkId(world, pair.Key),
                world.Has<Office>(pair.Key) ? world.Get<Office>(pair.Key).OfficeName : $"Store {GetNetworkId(world, pair.Key)}",
                pair.Value.OrderBy(item => item.ItemIndex).ToList()))
            .ToList();

        return new ConsumptionStorePage(rows.Skip(Math.Max(0, skip)).Take(Math.Clamp(take, 1, 500)).ToList(), rows.Count);
    }
}
