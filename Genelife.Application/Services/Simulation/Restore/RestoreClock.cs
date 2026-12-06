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

/// <summary>Puts the clock back where the save stopped and marks every loaded player absent until they log in.</summary>
internal sealed class RestoreClock : RestoreStep
{
    public RestoreClock(SimulationEngine engine, RestoredWorld restored) : base(engine, restored)
    {
    }

    /// <summary>Applies this step; the caller holds the world write lock.</summary>
    public void Apply()
    {
        var networkIds = Restored.NetworkIds;

        var state = Restored.State;

        tick = state.Tick;

        if (!state.BalanceBackfilled)
            BackfillBalanceStock(state, tick);

        // A load starts with NOBODY connected: every restored player-owned genos
        // is absent until its owner logs in (MarkPlayerConnected, which also drops
        // PlayerPresenceSystem's derived marker). Without this the marker would
        // only ever appear on a disconnect, so a restart left every offline
        // player decaying and undecided — the bug this rule fixes.
        EstablishAbsenceForLoadedPlayers();
    }

        /// <summary>
        /// One-time migration for saves created before the 2026-11 balance pass.
        /// New saves are captured with <see cref="PersistedWorldState.BalanceBackfilled"/>
        /// set, so this only runs for legacy snapshots.
        /// </summary>
        private void BackfillBalanceStock(PersistedWorldState state, long tick)
        {
            var living = economy!.Life.Index.TotalLiving;
            var pensionSeed = economy.Options.SeededPensionFundPerGenos * living;
            if (!economy.Pension.Balance.IsPositive && pensionSeed.IsPositive &&
                economy.Government.Balance >= pensionSeed)
            {
                economy.Government.Balance -= pensionSeed;
                economy.Pension.Balance += pensionSeed;
                economy.Ledger.Record(
                    Guid.NewGuid(),
                    tick,
                    LedgerKind.PensionContribution,
                    EconomyAccountIds.Government,
                    EconomyAccountIds.PensionFund,
                    pensionSeed,
                    "restore.pension.backfill");
            }

            var companies = new List<Entity>();
            world!.Query(in new QueryDescription().WithAll<CompanyName, NetworkId>(),
                (Entity entity, ref CompanyName _, ref NetworkId _) => companies.Add(entity));
            companies.Sort((a, b) =>
            {
                var hasA = Restored.NetworkIds.TryGetNetworkId(a, out var idA);
                var hasB = Restored.NetworkIds.TryGetNetworkId(b, out var idB);
                if (hasA && hasB)
                    return idA.Value.CompareTo(idB.Value);
                return a.Id.CompareTo(b.Id);
            });

            var companyOwnedProperties = 0;
            world!.Query(in new QueryDescription().WithAll<Property>(),
                (ref Property property) =>
                {
                    if (property.Owner != Entity.Null)
                        companyOwnedProperties++;
                });

            if (companyOwnedProperties == 0 && companies.Count > 0)
            {
                var basicProperties = new List<Entity>();
                world!.Query(in new QueryDescription().WithAll<Property>(),
                    (Entity entity, ref Property property) =>
                    {
                        if (property.Owner == Entity.Null && !property.IsShelter &&
                            property.Name.Contains("Basic", StringComparison.OrdinalIgnoreCase))
                            basicProperties.Add(entity);
                    });

                for (var i = 0; i < basicProperties.Count; i++)
                {
                    var owner = companies[i % companies.Count];
                    economy.Housing.SetPropertyOwner(basicProperties[i], owner);
                    var data = world!.Get<Property>(basicProperties[i]);
                    data.Owner = owner;
                    world.Get<Property>(basicProperties[i]) = data;
                }
            }

            // Legacy saves keep the old 2-company stock. Run one growth year now;
            // subsequent years are handled by the registered JobGrowthSystem.
            new JobGrowthSystem(world!, Restored.NetworkIds, economy, employmentIndex!, mapContext).Update(tick);

            state.BalanceBackfilled = true;
        }

        /// <summary>
        /// Marks every player-owned genos absent at the end of a world load. Nobody is
        /// connected during a load, so this is the correct initial state, and it is
        /// established here rather than waiting for the first tick so the marker is
        /// already correct before any system runs. <c>MarkPlayerConnected</c> clears it
        /// on login (and <see cref="PlayerPresenceSystem"/> keeps it in step afterwards).
        ///
        /// This is the fix for the load/reset case: without it, a genos was only ever
        /// marked on a disconnect, so a server restart left every offline player's genos
        /// decaying and undecided — exactly the state the offline-continuity rule exists
        /// to prevent.
        /// </summary>
        private void EstablishAbsenceForLoadedPlayers()
        {
            if (world is null)
                return;

            var owned = new List<Entity>();
            world.Query(in PlayerOwnedQuery, (Entity entity, ref PlayerControlled _) => owned.Add(entity));

            foreach (var entity in owned)
            {
                if (!world.IsAlive(entity) || !world.Has<PlayerControlled>(entity))
                    continue;

                if (string.IsNullOrWhiteSpace(world.Get<PlayerControlled>(entity).PlayerId))
                    continue;

                if (!world.Has<Absent>(entity))
                    world.Add(entity, new Absent(tick));
            }
        }
}
