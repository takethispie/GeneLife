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
/// The housing read models: the housing status, properties with their units,
/// households, the rent roll, construction projects and the housing metric history.
/// <para>
/// Assumes the caller holds the engine lock: every member is invoked from a
/// <c>SimulationEngine</c> lock scope, and this class never takes the lock itself.
/// </para>
/// </summary>
internal sealed class HousingQueries
{
    private readonly SimulationEngine engine;

    public HousingQueries(SimulationEngine engine) => this.engine = engine;

    private EconomyContext? economy => engine.EconomyUnlocked;
    private World? world => engine.WorldUnlocked;
    private SimulationClock clock => engine.ClockState;
    private long tick => engine.TickUnlocked;
    private NetworkIdRegistry networkIds => engine.NetworkIdsUnlocked;

    private static ulong GetNetworkId(World world, Entity entity) => SimulationEngine.GetNetworkId(world, entity);

    private static decimal Median(List<decimal> values) => SimulationEngine.Median(values);
    private static ulong? NullableId(World world, Entity entity) => SimulationEngine.NullableId(world, entity);
    private static string Name(World world, Entity entity) => SimulationEngine.Name(world, entity);
    private static string HeadName(World world, Entity household) => SimulationEngine.HeadName(world, household);
    private static string OwnerName(World world, Entity owner) => SimulationEngine.OwnerName(world, owner);
    private static string OwnerType(World world, Entity owner) => SimulationEngine.OwnerType(world, owner);

    public HousingStatus BuildHousingStatus()
    {
        return BuildHousingStatusLocked();
    }

    /// <summary>
    /// The <see cref="BuildHousingStatus"/> body for a caller that already holds the world: the
    /// read-locked <c>/api/data</c> build cannot upgrade a read lock to a write lock.
    /// </summary>
    public HousingStatus BuildHousingStatusLocked()
    {
        if (economy is null || world is null)
            return new HousingStatus();

        var currentWorld = world;
        var registry = economy.Housing;
        var properties = 0;
        var units = 0;
        var occupied = 0;
        var vacant = 0;
        var shelterBeds = 0;
        var shelterOccupied = 0;
        var overcrowded = 0;
        var belowCondition = 0;

        currentWorld.Query(in new QueryDescription().WithAll<Property>(), (ref Property _) => properties++);
        currentWorld.Query(in new QueryDescription().WithAll<HousingUnit>(), (ref HousingUnit unit) =>
        {
            units++;
            if (unit.IsVacant)
                vacant++;
            else
                occupied++;
            if (unit.Tier == HousingTier.Shelter)
            {
                shelterBeds++;
                if (!unit.IsVacant)
                    shelterOccupied++;
            }
            if (unit.IsOvercrowded)
                overcrowded++;
            if (unit.Condition < 0.2f)
                belowCondition++;
        });

        var sheltered = 0;
        var homeless = 0;
        var rentArrears = Money.Zero;
        var utilityArrears = Money.Zero;
        var burdens = new List<decimal>();
        var finance = new HouseholdFinanceService(currentWorld, economy);
        currentWorld.Query(in new QueryDescription().WithAll<Household>(), (Entity entity, ref Household household) =>
        {
            if (household.Tenure == Tenure.Sheltered)
                sheltered++;
            if (household.Unit == Entity.Null)
                homeless++;
            rentArrears += household.RentArrears;
            utilityArrears += household.UtilityArrears;
            if (household.Tenure == Tenure.Renter)
            {
                var income = finance.MonthlyIncome(entity);
                if (income.IsPositive)
                    burdens.Add(household.MonthlyRent.Cents / (decimal)income.Cents);
            }
        });

        var activeProjects = 0;
        var constructionUnits = 0;
        currentWorld.Query(in new QueryDescription().WithAll<ConstructionProject>(), (ref ConstructionProject project) =>
        {
            activeProjects++;
            constructionUnits += project.Units;
        });

        var latest = registry.MetricHistory.Count > 0 ? registry.MetricHistory[^1] : null;
        var health = HousingHealth.Evaluate(latest);

        return new HousingStatus
        {
            Properties = properties,
            Units = units,
            OccupiedUnits = occupied,
            VacantUnits = vacant,
            ShelterBeds = shelterBeds,
            ShelteredHouseholds = sheltered,
            HomelessHouseholds = homeless,
            OvercrowdedUnits = overcrowded,
            UnitsBelowCondition = belowCondition,
            ActiveProjects = activeProjects,
            ConstructionUnits = constructionUnits,
            VacancyRate = units > 0 ? vacant / (decimal)units : 0m,
            RentIndex = registry.Market.Index,
            RentRoll = registry.TotalRentRoll().Units,
            RentCollectedThisMonth = registry.Market.RentCollectedThisMonth.Units,
            UtilityCollectedThisMonth = registry.Market.UtilityCollectedThisMonth.Units,
            UpkeepPaidThisMonth = registry.Market.UpkeepPaidThisMonth.Units,
            RentArrears = rentArrears.Units,
            UtilityArrears = utilityArrears.Units,
            MedianRentBurden = Median(burdens),
            ShelterOccupancy = shelterBeds > 0 ? shelterOccupied / (decimal)shelterBeds : 0m,
            EvictionsThisYear = registry.Market.EvictionsThisYear,
            MovesThisYear = registry.Market.MovesThisYear,
            Year = clock.YearOf(tick),
            Month = clock.MonthOfYear(tick),
            Health = health.Select(check => new HousingHealthCheckStatus
            {
                Name = check.Name,
                Level = check.Level.ToString(),
                Detail = check.Detail
            }).ToList()
        };
    }


    public List<HousingPropertyStatus> BuildHousingProperties()
    {
        if (economy is null || world is null)
            return new List<HousingPropertyStatus>();

        var currentWorld = world;
        var registry = economy.Housing;
        var allocator = new HousingAllocator(currentWorld, economy);
        var result = new List<HousingPropertyStatus>();

        var properties = new List<(Entity Entity, Property Property)>();
        currentWorld.Query(in new QueryDescription().WithAll<Property>(),
            (Entity entity, ref Property property) => properties.Add((entity, property)));
        properties.Sort((a, b) => a.Entity.Id.CompareTo(b.Entity.Id));

        foreach (var (entity, property) in properties)
        {
            var status = new HousingPropertyStatus
            {
                NetworkId = GetNetworkId(currentWorld, entity),
                Name = property.Name,
                District = property.District,
                OwnerNetworkId = NullableId(currentWorld, property.Owner),
                Owner = OwnerName(currentWorld, property.Owner),
                OwnerType = OwnerType(currentWorld, property.Owner),
                UnitCount = property.UnitCount,
                Condition = property.Condition,
                Neighbourhood = property.NeighbourhoodScore,
                MonthlyUpkeep = property.MonthlyUpkeep.Units,
                IsShelter = property.IsShelter
            };

            if (registry.UnitsByProperty.TryGetValue(entity, out var units))
            {
                foreach (var unitEntity in units)
                {
                    if (!currentWorld.IsAlive(unitEntity) || !currentWorld.Has<HousingUnit>(unitEntity))
                        continue;

                    var unit = currentWorld.Get<HousingUnit>(unitEntity);
                    var household = registry.HouseholdIn(unitEntity);
                    var householdId = NullableId(currentWorld, household);
                    status.Units.Add(new HousingUnitStatus
                    {
                        NetworkId = GetNetworkId(currentWorld, unitEntity),
                        UnitNumber = unit.UnitNumber,
                        Tier = unit.Tier.ToString(),
                        Capacity = unit.Capacity,
                        Occupants = registry.MemberCount(household),
                        BaseRent = unit.BaseRent.Units,
                        MarketRent = allocator.MarketRent(unitEntity).Units,
                        PurchasePrice = unit.PurchasePrice.Units,
                        Condition = unit.Condition,
                        IsVacant = unit.IsVacant,
                        IsOvercrowded = unit.IsOvercrowded,
                        IsCondemned = unit.IsCondemned,
                        HouseholdNetworkId = householdId,
                        Household = household == Entity.Null ? string.Empty : HeadName(currentWorld, household)
                    });

                    if (unit.IsVacant)
                        status.VacantUnits++;
                    else
                        status.OccupiedUnits++;
                }
            }

            status.UnitCount = status.Units.Count;
            result.Add(status);
        }

        return result;
    }

    public List<HouseholdStatus> BuildHouseholds()
    {
        if (economy is null || world is null)
            return new List<HouseholdStatus>();

        var currentWorld = world;
        var registry = economy.Housing;
        var finance = new HouseholdFinanceService(currentWorld, economy);
        var households = new List<(Entity Entity, Household Household)>();
        currentWorld.Query(in new QueryDescription().WithAll<Household>(),
            (Entity entity, ref Household household) => households.Add((entity, household)));
        households.Sort((a, b) => a.Entity.Id.CompareTo(b.Entity.Id));

        var result = new List<HouseholdStatus>();
        foreach (var (entity, household) in households)
        {
            var unit = household.Unit;
            var unitData = unit != Entity.Null && currentWorld.IsAlive(unit) && currentWorld.Has<HousingUnit>(unit)
                ? currentWorld.Get<HousingUnit>(unit)
                : default;
            var property = unitData.Property != Entity.Null && currentWorld.IsAlive(unitData.Property) &&
                           currentWorld.Has<Property>(unitData.Property)
                ? currentWorld.Get<Property>(unitData.Property)
                : default;

            var members = new List<string>();
            foreach (var member in registry.GetMembers(entity))
            {
                if (currentWorld.IsAlive(member) && currentWorld.Has<GenName>(member))
                    members.Add(currentWorld.Get<GenName>(member).Name);
            }

            result.Add(new HouseholdStatus
            {
                NetworkId = GetNetworkId(currentWorld, entity),
                HeadNetworkId = GetNetworkId(currentWorld, household.Head),
                Head = Name(currentWorld, household.Head),
                UnitNetworkId = NullableId(currentWorld, unit),
                Unit = unitData.UnitNumber ?? string.Empty,
                District = property.District ?? string.Empty,
                Property = property.Name ?? string.Empty,
                Tenure = household.Tenure.ToString(),
                Members = registry.MemberCount(entity),
                Earners = finance.Earners(entity),
                MonthlyRent = household.MonthlyRent.Units,
                MonthlyIncome = finance.MonthlyIncome(entity).Units,
                RentArrears = household.RentArrears.Units,
                UtilityArrears = household.UtilityArrears.Units,
                Debt = household.Debt.Units,
                ArrearsCycles = household.ArrearsCycles,
                NoticeStage = household.NoticeStage,
                CureDeadlineTick = household.CureDeadlineTick,
                Overcrowded = unit != Entity.Null && unitData.OccupantCount > unitData.Capacity,
                NoUtilities = household.NoUtilities,
                Homeless = unit == Entity.Null,
                MembersList = members
            });
        }

        return result;
    }

    public List<HousingRentRollStatus> BuildHousingRentRoll()
    {
        if (economy is null || world is null)
            return new List<HousingRentRollStatus>();

        var currentWorld = world;
        var registry = economy.Housing;
        var result = new List<HousingRentRollStatus>();

        foreach (var (owner, units) in registry.UnitsByOwner)
        {
            var status = new HousingRentRollStatus
            {
                OwnerNetworkId = NullableId(currentWorld, owner),
                Owner = OwnerName(currentWorld, owner),
                OwnerType = OwnerType(currentWorld, owner)
            };

            foreach (var unit in units)
            {
                if (!currentWorld.IsAlive(unit) || !currentWorld.Has<HousingUnit>(unit))
                    continue;
                status.Units++;
                var household = registry.HouseholdIn(unit);
                if (household == Entity.Null || !currentWorld.IsAlive(household) ||
                    !currentWorld.Has<Household>(household))
                    continue;

                var data = currentWorld.Get<Household>(household);
                status.OccupiedUnits++;
                status.RentRoll += data.MonthlyRent.Units;
                status.RentArrears += data.RentArrears.Units;
                status.UtilityArrears += data.UtilityArrears.Units;
            }

            result.Add(status);
        }

        result.Sort((a, b) => b.RentRoll.CompareTo(a.RentRoll));
        return result;
    }

    public List<HousingConstructionStatus> BuildHousingConstructionProjects()
    {
        if (economy is null || world is null)
            return new List<HousingConstructionStatus>();

        var currentWorld = world;
        var result = new List<HousingConstructionStatus>();
        currentWorld.Query(in new QueryDescription().WithAll<ConstructionProject>(),
            (Entity entity, ref ConstructionProject project) =>
            {
                result.Add(new HousingConstructionStatus
                {
                    NetworkId = GetNetworkId(currentWorld, entity),
                    DeveloperNetworkId = NullableId(currentWorld, project.Developer),
                    Developer = OwnerName(currentWorld, project.Developer),
                    District = project.District,
                    Tier = project.Tier.ToString(),
                    Units = project.Units,
                    MonthsRemaining = project.MonthsRemaining,
                    Cost = project.Cost.Units,
                    PaidToDate = project.PaidToDate.Units
                });
            });
        return result;
    }

    public List<HousingSnapshotStatus> BuildHousingMetricHistory(int years = 20)
    {
        if (economy is null)
            return new List<HousingSnapshotStatus>();

        return economy.Housing.MetricHistory
            .TakeLast(Math.Max(1, years))
            .Select(snapshot => new HousingSnapshotStatus
            {
                Tick = snapshot.Tick,
                Year = snapshot.Year,
                Properties = snapshot.Properties,
                Units = snapshot.Units,
                OccupiedUnits = snapshot.OccupiedUnits,
                VacantUnits = snapshot.VacantUnits,
                ShelterBeds = snapshot.ShelterBeds,
                ShelteredHouseholds = snapshot.ShelteredHouseholds,
                HomelessHouseholds = snapshot.HomelessHouseholds,
                OvercrowdedUnits = snapshot.OvercrowdedUnits,
                UnitsBelowCondition = snapshot.UnitsBelowCondition,
                VacancyRate = snapshot.VacancyRate,
                RentIndex = snapshot.RentIndex,
                RentRoll = snapshot.RentRoll.Units,
                RentCollected = snapshot.RentCollected.Units,
                RentArrears = snapshot.RentArrears.Units,
                UtilityArrears = snapshot.UtilityArrears.Units,
                UpkeepPaid = snapshot.UpkeepPaid.Units,
                EvictionsThisYear = snapshot.EvictionsThisYear,
                ConstructionUnits = snapshot.ConstructionUnits,
                MedianRentBurden = snapshot.MedianRentBurden,
                ShelterOccupancy = snapshot.ShelterOccupancy
            })
            .ToList();
    }






}
