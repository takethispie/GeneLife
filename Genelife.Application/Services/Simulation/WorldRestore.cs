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
/// Rebuilds a whole world from a persisted snapshot, one ordered step at a time.
///
/// <para>
/// Assumes the caller holds the engine's write lock. <c>Restore</c> is called from
/// <c>SimulationEngine.RestoreCore</c> immediately after <c>Initialize</c> has built the world from
/// the saved map spec, and it never takes the lock itself (it cannot: <c>@lock</c> is private to the
/// engine).
/// </para>
/// </summary>
internal sealed class WorldRestore
{
    private readonly SimulationEngine engine;

    public WorldRestore(SimulationEngine engine) => this.engine = engine;

    /// <summary>
    /// Applies one persisted state on top of the freshly initialised world. The caller holds the
    /// world write lock; this method assumes it and never takes it.
    /// </summary>
    public void Restore(
        PersistedWorldState state,
        LoadedEntityState entities,
        NetworkIdRegistry networkIds,
        PersistedMapRestorePlan? plan)
    {
        var restored = new RestoredWorld(state, entities, networkIds, plan);

        // The order matters: each step restores what the next one resolves against.
        new RestorePlane(engine, restored).Apply();
        new RestoreOrganisations(engine, restored).Apply();
        new RestoreGenoses(engine, restored).Apply();
        new RestoreGenosCareers(engine, restored).Apply();
        new RestoreHousing(engine, restored).Apply();
        new RestoreSocial(engine, restored).Apply();
        new RestorePlayers(engine, restored).Apply();
        new RestorePlayerSociety(engine, restored).Apply();
        new RestoreConsumption(engine, restored).Apply();
        new RestoreIndices(engine, restored).Apply();
        new RestoreHousingMarket(engine, restored).Apply();
        new RestoreEconomyState(engine, restored).Apply();
        new RestoreLifecycle(engine, restored).Apply();
        new RestoreFiscal(engine, restored).Apply();
        new RestoreClock(engine, restored).Apply();
    }
}
