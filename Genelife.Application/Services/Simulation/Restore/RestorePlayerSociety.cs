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

/// <summary>Player lives, the social graph, privacy settings, relationship invitations and family invitations.</summary>
internal sealed class RestorePlayerSociety : RestoreStep
{
    public RestorePlayerSociety(SimulationEngine engine, RestoredWorld restored) : base(engine, restored)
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
        var postingEntities = Restored.Postings;
        var propertyEntities = Restored.Properties;
        var unitEntities = Restored.Units;
        var householdEntities = Restored.Households;

        foreach (var persisted in state.PlayerLives)
        {
            if (!genosEntities.TryGetValue(persisted.GenosNetworkId, out var genos) || !world!.IsAlive(genos))
                continue;

            if (persisted.HasEmployment)
            {
                Entity office = Entity.Null;
                if (persisted.EmploymentOfficeNetworkId != 0)
                    officeEntities.TryGetValue(persisted.EmploymentOfficeNetworkId, out office);
                if (office == Entity.Null && world.Has<Employee>(genos))
                    office = world.Get<Employee>(genos).Office;

                world.Add(genos, new PlayerEmployment(
                    office,
                    persisted.HiredTick,
                    Enum.TryParse<PlayerEmploymentSource>(persisted.EmploymentSource, out var source)
                        ? source
                        : PlayerEmploymentSource.PlayerApplied)
                {
                    LastAttendedTick = persisted.LastAttendedTick,
                    ConsecutiveMissedShifts = persisted.ConsecutiveMissedShifts,
                    AttendedThisMonth = persisted.AttendedThisMonth
                });
            }

            Entity household = Entity.Null;
            if (persisted.HouseholdNetworkId != 0)
                householdEntities.TryGetValue(persisted.HouseholdNetworkId, out household);
            Entity unit = Entity.Null;
            if (persisted.UnitNetworkId != 0)
                unitEntities.TryGetValue(persisted.UnitNetworkId, out unit);

            if (household != Entity.Null)
            {
                world.Add(genos, new PlayerHousing(
                    household,
                    unit,
                    persisted.LeaseStartTick,
                    new Money(persisted.DepositCents))
                {
                    LeaseActive = persisted.LeaseActive
                });

                if (!world.Has<HouseholdPantry>(household))
                {
                    world.Add(household, new HouseholdPantry
                    {
                        FoodUnits = persisted.FoodUnits,
                        HouseholdGoods = persisted.HouseholdGoods,
                        LastPurchaseTick = persisted.LastPurchaseTick
                    });
                }
            }
            else if (!world.Has<HouseholdPantry>(genos) &&
                     (persisted.FoodUnits != 0 || persisted.HouseholdGoods != 0))
            {
                world.Add(genos, new HouseholdPantry
                {
                    FoodUnits = persisted.FoodUnits,
                    HouseholdGoods = persisted.HouseholdGoods,
                    LastPurchaseTick = persisted.LastPurchaseTick
                });
            }

            if (persisted.JobOfferId != Guid.Empty &&
                postingEntities.TryGetValue(persisted.JobOfferPostingNetworkId, out var posting))
            {
                officeEntities.TryGetValue(persisted.JobOfferOfficeNetworkId, out var offerOffice);
                world.Add(genos, new PlayerJobOffer
                {
                    OfferId = persisted.JobOfferId,
                    Posting = posting,
                    Office = offerOffice,
                    Position = persisted.JobOfferPosition,
                    SalaryPerCycle = new Money(persisted.JobOfferSalaryCents),
                    CreatedTick = persisted.JobOfferCreatedTick,
                    ExpiresTick = persisted.JobOfferExpiresTick
                });
            }

            if (persisted.LeaseOfferId != Guid.Empty &&
                unitEntities.TryGetValue(persisted.LeaseOfferUnitNetworkId, out var offerUnit))
            {
                propertyEntities.TryGetValue(persisted.LeaseOfferPropertyNetworkId, out var offerProperty);
                world.Add(genos, new PlayerLeaseOffer
                {
                    OfferId = persisted.LeaseOfferId,
                    Unit = offerUnit,
                    Property = offerProperty,
                    MonthlyRent = new Money(persisted.LeaseOfferRentCents),
                    CreatedTick = persisted.LeaseOfferCreatedTick,
                    ExpiresTick = persisted.LeaseOfferExpiresTick
                });
            }
        }

        foreach (var persisted in entities.FamilyInvitations)
        {
            if (!genosEntities.TryGetValue(persisted.FromGenosNetworkId, out var from) ||
                !genosEntities.TryGetValue(persisted.ToGenosNetworkId, out var to))
                continue;
            if (!Enum.TryParse<FamilyInvitationKind>(persisted.Kind, out var kind) ||
                !Enum.TryParse<FamilyInvitationStatus>(persisted.Status, out var status))
                continue;

            var entity = world!.Create(new FamilyInvitation(
                persisted.Id,
                from,
                to,
                kind,
                persisted.CreatedTick,
                persisted.ExpiresTick)
            {
                Status = status
            });
            if (persisted.NetworkId != 0)
            {
                var invitationId = new NetworkId(persisted.NetworkId);
                world.Add(entity, invitationId);
                networkIds.AllocateWithValue(entity, invitationId);
            }
            else
            {
                world.Add(entity, networkIds.Allocate(entity));
            }
        }
    }
}
