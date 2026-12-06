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
/// The consumption admin commands.
/// Applies one command of its family; the caller holds the engine's write lock.
/// </summary>
internal sealed class AdminConsumptionCommands : AdminCommandHandler
{
    public AdminConsumptionCommands(SimulationEngine engine) : base(engine)
    {
    }

    /// <summary>Applies one command of this family.</summary>
    public object? Apply(World world, AdminCommand command)
    {
        var tick = this.tick;
        switch (command)
        {
            case RestockStoreCommand restock:
            {
                if (!networkIds.TryGetEntity(new NetworkId(restock.StoreNetworkId), out var store) ||
                    !world.Has<Office>(store))
                    throw new InvalidOperationException("Store not found.");

                var grocery = new Genelife.Consumption.GroceryStoreService(
                    world,
                    economy!,
                    entity => networkIds.AllocateInfrastructure(entity));
                var outcome = grocery.RestockStore(store, tick, economy!.Clock.MonthOfYear(tick));
                economy.Emit(new ConsumptionAdminActionApplied(
                    restock.CommandId,
                    "restock",
                    restock.IssuedBy,
                    restock.StoreNetworkId.ToString(),
                    restock.Reason,
                    tick));
                if (outcome.Needed && !outcome.Restocked)
                    throw new InvalidOperationException(
                        "Restock failed: neither the store nor the government can fund the supplier cost.");
                return new
                {
                    store = restock.StoreNetworkId,
                    restocked = outcome.Restocked,
                    units = outcome.Units,
                    costCents = outcome.Cost.Cents
                };
            }

            case RepairUtilityNetworkCommand repair:
            {
                if (!Enum.TryParse<UtilityService>(repair.Service, ignoreCase: true, out var service))
                    throw new InvalidOperationException("Unknown utility service.");

                var utility = new Genelife.Consumption.UtilityNetworkService(
                    world,
                    economy!,
                    entity => networkIds.AllocateInfrastructure(entity),
                    economy!.UtilityOptions);
                var cost = Money.FromUnits(repair.Units * 2m);
                if (!utility.ExpandCapacity(service, repair.Units, cost, tick))
                    throw new InvalidOperationException("Utility network repair failed.");

                economy.Emit(new ConsumptionAdminActionApplied(
                    repair.CommandId,
                    "utility-repair",
                    repair.IssuedBy,
                    repair.Service,
                    repair.Reason,
                    tick));
                return new { service = service.ToString(), units = repair.Units };
            }

            default:
                throw new InvalidOperationException("Unknown admin command.");
        }
    }
}
