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

/// <summary>Houses, their units and households — the entities housing and consumption hang off.</summary>
internal sealed class RestoreHousing : RestoreStep
{
    public RestoreHousing(SimulationEngine engine, RestoredWorld restored) : base(engine, restored)
    {
    }

    /// <summary>Applies this step; the caller holds the world write lock.</summary>
    public void Apply()
    {
        var state = Restored.State;
        var entities = Restored.Entities;
        var networkIds = Restored.NetworkIds;
        var genosEntities = Restored.Genoses;
        var propertyEntities = Restored.Properties;
        var unitEntities = Restored.Units;
        var householdEntities = Restored.Households;


        foreach (var household in entities.Households)
        {
            if (!genosEntities.TryGetValue(household.HeadNetworkId, out var head))
                continue;

            var entity = world!.Create(new Household
            {
                Head = head,
                Unit = Entity.Null,
                Tenure = Enum.TryParse<Tenure>(household.Tenure, out var tenure)
                    ? tenure
                    : Tenure.Renter,
                MonthlyRent = new Money(household.MonthlyRentCents),
                MoveInTick = household.MoveInTick,
                ArrearsCycles = household.ArrearsCycles,
                RentArrears = new Money(household.RentArrearsCents),
                UtilityArrears = new Money(household.UtilityArrearsCents),
                Debt = new Money(household.DebtCents),
                LastRentTick = household.LastRentTick,
                LastUtilityTick = household.LastUtilityTick,
                NoticeStage = household.NoticeStage,
                NoticeStartedTick = household.NoticeStartedTick,
                CureDeadlineTick = household.CureDeadlineTick,
                LastMoveTick = household.LastMoveTick,
                OverburdenMonths = household.OverburdenMonths,
                NoUtilities = household.NoUtilities,
                MemberCount = household.MemberCount
            });
            var networkId = new NetworkId(household.NetworkId);
            world.Add(entity, networkId);
            networkIds.AllocateWithValue(entity, networkId);
            householdEntities[household.NetworkId] = entity;
        }


        foreach (var property in entities.Properties)
        {
            var entity = world!.Create(new Property(
                property.Name,
                property.District,
                ResolveHousingOwner(property.OwnerNetworkId),
                property.UnitCount,
                property.Condition,
                property.Neighbourhood,
                new Money(property.MonthlyUpkeepCents),
                property.IsShelter));
            var networkId = new NetworkId(property.NetworkId);
            world.Add(entity, networkId);
            networkIds.AllocateWithValue(entity, networkId);
            propertyEntities[property.NetworkId] = entity;
        }

        foreach (var unit in entities.HousingUnits)
        {
            if (!propertyEntities.TryGetValue(unit.PropertyNetworkId, out var property))
                continue;

            var entity = world!.Create(new HousingUnit(
                property,
                unit.UnitNumber,
                Enum.TryParse<HousingTier>(unit.Tier, out var tier)
                    ? tier
                    : HousingTier.Basic,
                unit.Capacity,
                new Money(unit.BaseRentCents),
                unit.Condition,
                unit.IsVacant,
                ResolveHousingOwner(unit.OwnerNetworkId),
                new Money(unit.PurchasePriceCents))
            {
                OccupantCount = unit.OccupantCount,
                IsCondemned = unit.IsCondemned
            });
            var networkId = new NetworkId(unit.NetworkId);
            world.Add(entity, networkId);
            networkIds.AllocateWithValue(entity, networkId);
            unitEntities[unit.NetworkId] = entity;

            // P1e: the arrival reserve's mark is a column on the unit's document, not a second answer from the
            // blob — units_held_for_arrival is the fact that puts it there.
            if (unit.IsHeldForArrival && !world.Has<Genelife.Components.Housing.HeldForArrival>(entity))
                world.Add(entity, new Genelife.Components.Housing.HeldForArrival());
        }

        foreach (var household in entities.Households)
        {
            if (!householdEntities.TryGetValue(household.NetworkId, out var entity))
                continue;
            var data = world!.Get<Household>(entity);
            if (household.UnitNetworkId != 0 &&
                unitEntities.TryGetValue(household.UnitNetworkId, out var unit))
                data.Unit = unit;
            world!.Get<Household>(entity) = data;
        }

        foreach (var member in entities.HouseholdMembers)
        {
            if (!householdEntities.TryGetValue(member.HouseholdNetworkId, out var household))
                continue;
            if (!genosEntities.TryGetValue(member.GenosNetworkId, out var genos))
                continue;
            if (world!.Has<HouseholdMember>(genos))
                continue;

            world.Add(genos, new HouseholdMember(
                household,
                Enum.TryParse<HouseholdRole>(member.Role, out var role)
                    ? role
                    : HouseholdRole.Other));
        }
    }
}
