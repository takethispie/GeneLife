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

/// <summary>The housing registry's market counters and metric history.</summary>
internal sealed class RestoreHousingMarket : RestoreStep
{
    public RestoreHousingMarket(SimulationEngine engine, RestoredWorld restored) : base(engine, restored)
    {
    }

    /// <summary>Applies this step; the caller holds the world write lock.</summary>
    public void Apply()
    {
        var state = Restored.State;

        economy!.Housing.Rebuild(world!);

        world!.Query(in new QueryDescription().WithAll<ConstructionProject, NetworkId>(),
            (Entity entity, ref ConstructionProject _, ref NetworkId nid) =>
                economy.Housing.AttachNetworkId(entity, nid));

        var market = state.HousingMarket ?? new PersistedHousingMarket();
        economy.Housing.Market.Index = market.Index;
        economy.Housing.Market.LastUpdatedTick = market.LastUpdatedTick;
        economy.Housing.Market.EvictionsThisYear = market.EvictionsThisYear;
        economy.Housing.Market.MovesThisYear = market.MovesThisYear;
        economy.Housing.Market.CompletionsThisYear = market.CompletionsThisYear;
        economy.Housing.Market.RentCollectedThisMonth = new Money(market.RentCollectedThisMonthCents);
        economy.Housing.Market.UtilityCollectedThisMonth = new Money(market.UtilityCollectedThisMonthCents);
        economy.Housing.Market.UpkeepPaidThisMonth = new Money(market.UpkeepPaidThisMonthCents);
        economy.Housing.Market.RentCollectedThisYear = new Money(market.RentCollectedThisYearCents);
        economy.Housing.Market.UtilityCollectedThisYear = new Money(market.UtilityCollectedThisYearCents);
        economy.Housing.Market.UpkeepPaidThisYear = new Money(market.UpkeepPaidThisYearCents);
        foreach (var district in market.Districts)
        {
            economy.Housing.Market.DistrictCapacity[district.Name] = district.Capacity;
            economy.Housing.Market.DistrictUnits[district.Name] = district.Units;
        }

        foreach (var snapshot in state.HousingMetricHistory)
        {
            economy.Housing.MetricHistory.Add(new HousingSnapshot(
                snapshot.Tick,
                snapshot.Year,
                snapshot.Properties,
                snapshot.Units,
                snapshot.OccupiedUnits,
                snapshot.VacantUnits,
                snapshot.ShelterBeds,
                snapshot.ShelteredHouseholds,
                snapshot.HomelessHouseholds,
                snapshot.OvercrowdedUnits,
                snapshot.UnitsBelowCondition,
                snapshot.VacancyRate,
                snapshot.RentIndex,
                new Money(snapshot.RentRollCents),
                new Money(snapshot.RentCollectedCents),
                new Money(snapshot.RentArrearsCents),
                new Money(snapshot.UtilityArrearsCents),
                new Money(snapshot.UpkeepPaidCents),
                snapshot.EvictionsThisYear,
                snapshot.ConstructionUnits,
                snapshot.MedianRentBurden,
                snapshot.ShelterOccupancy));
        }
    }
}
