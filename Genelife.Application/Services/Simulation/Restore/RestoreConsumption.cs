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

/// <summary>Utility networks, service links, meters, store inventories, nutrition and the two bootstraps.</summary>
internal sealed class RestoreConsumption : RestoreStep
{
    public RestoreConsumption(SimulationEngine engine, RestoredWorld restored) : base(engine, restored)
    {
    }

    /// <summary>Applies this step; the caller holds the world write lock.</summary>
    public void Apply()
    {
        var state = Restored.State;
        var entities = Restored.Entities;
        var networkIds = Restored.NetworkIds;
        var genosEntities = Restored.Genoses;
        var officeEntities = Restored.Offices;
        var propertyEntities = Restored.Properties;
        var householdEntities = Restored.Households;
        var utilityNetworkEntities = Restored.UtilityNetworks;

        foreach (var persisted in state.UtilityNetworks)
        {
            var entity = world!.Create(new UtilityNetwork
            {
                Service = Enum.TryParse<UtilityService>(persisted.Service, out var service)
                    ? service
                    : UtilityService.Water,
                Production = Math.Max(0, persisted.Production),
                Capacity = Math.Max(0, persisted.Capacity),
                Load = Math.Max(0, persisted.Load),
                Reserve = Math.Max(0, persisted.Reserve),
                State = Enum.TryParse<UtilityNetworkState>(persisted.State, out var networkState)
                    ? networkState
                    : UtilityNetworkState.Normal
            });
            var networkId = new NetworkId(persisted.NetworkId);
            world.Add(entity, networkId);
            networkIds.AllocateWithValue(entity, networkId);
            utilityNetworkEntities[persisted.NetworkId] = entity;
        }

        foreach (var persisted in state.ServiceLinks)
        {
            Entity building = Entity.Null;
            if (!propertyEntities.TryGetValue(persisted.BuildingNetworkId, out building))
                officeEntities.TryGetValue(persisted.BuildingNetworkId, out building);
            if (building == Entity.Null ||
                !utilityNetworkEntities.TryGetValue(persisted.UtilityNetworkId, out var network) ||
                !Enum.TryParse<UtilityService>(persisted.Service, out var service))
                continue;

            var entity = world!.Create(
                new BuildingServiceLink
                {
                    Network = network,
                    Service = service,
                    Demand = Math.Max(0, persisted.Demand),
                    Connected = persisted.Connected,
                    Priority = persisted.Priority
                },
                new ServiceLinkOwner { Building = building });
            var linkId = persisted.NetworkId != 0
                ? new NetworkId(persisted.NetworkId)
                : networkIds.Allocate(entity);
            world.Add(entity, linkId);
            if (persisted.NetworkId != 0)
                networkIds.AllocateWithValue(entity, linkId);
        }

        foreach (var persisted in entities.HouseholdMeters)
        {
            if (!householdEntities.TryGetValue(persisted.HouseholdNetworkId, out var household))
                continue;
            world!.Add(household, new HouseholdMeter
            {
                WaterUsage = Math.Max(0, persisted.WaterUsage),
                ElectricityUsage = Math.Max(0, persisted.ElectricityUsage),
                WaterLevel = Enum.TryParse<ServiceLevel>(persisted.WaterLevel, out var waterLevel)
                    ? waterLevel
                    : ServiceLevel.Full,
                ElectricityLevel = Enum.TryParse<ServiceLevel>(persisted.ElectricityLevel, out var electricityLevel)
                    ? electricityLevel
                    : ServiceLevel.Full,
                Arrears = new Money(persisted.ArrearsCents),
                LastReadingTick = persisted.LastReadingTick,
                ConsecutivePoorMonths = Math.Max(0, persisted.ConsecutivePoorMonths),
                LastCutOffTick = persisted.LastCutOffTick
            });
        }

        foreach (var persisted in state.StoreInventories)
        {
            if (!officeEntities.TryGetValue(persisted.StoreNetworkId, out var store))
                continue;
            var entity = world!.Create(
                new StoreInventory
                {
                    ItemIndex = persisted.ItemIndex,
                    Stock = Math.Max(0, persisted.Stock),
                    CurrentPrice = new Money(persisted.CurrentPriceCents),
                    LastRestockTick = persisted.LastRestockTick
                },
                new StoreStockLink { Store = store });
            var inventoryId = persisted.NetworkId != 0
                ? new NetworkId(persisted.NetworkId)
                : networkIds.Allocate(entity);
            world.Add(entity, inventoryId);
            if (persisted.NetworkId != 0)
                networkIds.AllocateWithValue(entity, inventoryId);
        }

        foreach (var persisted in state.Nutrition)
        {
            if (!genosEntities.TryGetValue(persisted.GenosNetworkId, out var genos))
                continue;
            world!.Add(genos, new NutritionState
            {
                Balance = Math.Clamp(persisted.Balance, -100, 100),
                ConsecutivePoorDays = Math.Max(0, persisted.ConsecutivePoorDays),
                LastMealTick = persisted.LastMealTick
            });
        }

        var consumptionBootstrap = new Genelife.Consumption.UtilityNetworkService(
            world!,
            economy!,
            entity => networkIds.AllocateInfrastructure(entity));
        consumptionBootstrap.EnsureNetworks();
        consumptionBootstrap.EnsureBuildingLinks();
        foreach (var (_, householdEntity) in householdEntities)
        {
            if (!world!.Has<HouseholdMeter>(householdEntity))
                world.Add(householdEntity, new HouseholdMeter
                {
                    WaterLevel = ServiceLevel.Full,
                    ElectricityLevel = ServiceLevel.Full
                });
        }

        var groceryBootstrap = new Genelife.Consumption.GroceryStoreService(
            world!,
            economy!,
            entity => networkIds.AllocateInfrastructure(entity));
        foreach (var (_, officeEntity) in officeEntities)
            groceryBootstrap.EnsureInventory(officeEntity, tick);
    }
}
