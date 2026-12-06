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
/// Shared state and entity resolution for the admin command handlers. Every handler is invoked
/// from the engine's drain loop with the world write lock already held, and none of them takes the
/// lock (they cannot: <c>@lock</c> is private to the engine).
/// </summary>
internal abstract class AdminCommandHandler
{
    private readonly SimulationEngine engine;


    protected AdminCommandHandler(SimulationEngine engine) => this.engine = engine;

    protected World world => engine.WorldUnlocked!;
    protected EconomyContext economy => engine.EconomyUnlocked!;
    protected long tick => engine.TickUnlocked;
    protected SimulationClock clock => engine.ClockState;
    protected NetworkIdRegistry networkIds => engine.NetworkIdsUnlocked;
    protected PlayerRegistry playerRegistry => engine.PlayerRegistryUnlocked;
    protected SystemRegistry? systems => engine.SystemsUnlocked;
    protected MapContext? mapContext => engine.MapContextUnlocked;
    protected RelationshipIndex relationshipIndex => engine.RelationshipIndexUnlocked;
    protected TrustService? trustService => engine.TrustServiceUnlocked;
    protected MovementIndex? movementIndex => engine.MovementIndexUnlocked;
    protected RelationshipService? relationshipService => engine.RelationshipServiceUnlocked;
    protected RelationshipOptions relationshipOptions => engine.RelationshipOptionsUnlocked;
    protected ReproductionOptions reproductionOptions => engine.ReproductionOptionsSeam;
    protected PregnancyService? pregnancyService => engine.PregnancyServiceUnlocked;
    protected GuardianshipService? guardianshipService => engine.GuardianshipServiceUnlocked;
    protected NewbornFactory? newbornFactory => engine.NewbornFactoryUnlocked;

    protected static ulong NetworkIdOf(World world, Entity entity) => SimulationEngine.NetworkIdOf(world, entity);
    protected PopulationGenerationResult GeneratePopulation(int totalGenoses, int seed, int? adults, int? children) => engine.GeneratePopulation(totalGenoses, seed, adults, children);
    protected EmploymentIndex? employmentIndex => engine.EmploymentIndexUnlocked;
    protected bool isRunning => engine.IsRunningUnlocked;

    protected void Emit(object @event) => engine.Emit(@event);
    protected static ulong GetNetworkId(World world, Entity entity) => SimulationEngine.GetNetworkId(world, entity);

    public Entity ResolveGenos(World world, ulong networkId)
    {
        if (!networkIds.TryGetEntity(new NetworkId(networkId), out var entity) ||
            !world.IsAlive(entity) || !world.Has<Alive>(entity) || world.Has<Dead>(entity))
            throw new InvalidOperationException($"Genos {networkId} not found.");
        return entity;
    }

    public void EmitFamilyAdminAction(
        AdminCommand command,
        string action,
        ulong subjectA,
        ulong subjectB,
        ulong subjectC)
    {
        var reason = command switch
        {
            ForcePartnershipCommand force => force.Reason,
            EndPartnershipCommand end => end.Reason,
            StartPregnancyCommand start => start.Reason,
            CancelPregnancyCommand cancel => cancel.Reason,
            AssignGuardianCommand assign => assign.Reason,
            ReleaseTrustCommand release => release.Reason,
            _ => string.Empty
        };

        economy?.Emit(new FamilyAdminActionApplied(
            command.CommandId,
            action,
            command.IssuedBy,
            reason,
            subjectA,
            subjectB,
            subjectC,
            tick));
    }

    public Entity ResolveCompany(World world, ulong networkId)
    {
        if (!networkIds.TryGetEntity(new NetworkId(networkId), out var entity) ||
            !world.IsAlive(entity) ||
            !world.Has<CompanyName>(entity))
            throw new InvalidOperationException("Company not found.");
        return entity;
    }

    public void DestroyByNetworkId(World world, ulong networkId)
    {
        var query = new QueryDescription().WithAll<NetworkId>();
        world.Query(in query, (Entity entity, ref NetworkId nid) =>
        {
            if (nid.Value == networkId)
                world.Destroy(entity);
        });
    }

    public void SetEntityAction(World world, ulong networkId, string actionType)
    {
        if (!Enum.TryParse<ActionType>(actionType, ignoreCase: true, out var action))
            return;

        var query = new QueryDescription().WithAll<NetworkId>();
        world.Query(in query, (Entity entity, ref NetworkId nid) =>
        {
            if (nid.Value == networkId && world.Has<CurrentAction>(entity))
            {
                ref var ca = ref world.Get<CurrentAction>(entity);
                ca = new CurrentAction(action, 0f);
            }
        });
    }
}
