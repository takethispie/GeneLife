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
/// Base for the ordered steps of a world restore. Each step assumes the caller holds the engine's
/// world write lock (the restore runs inside it) and never takes the lock itself.
///
/// <para>
/// The engine owns the world, its services and the lock; the forwards below are plain reads of the
/// state a step rebuilds into. <c>tick</c> is the one field a step writes back.
/// </para>
/// </summary>
internal abstract class RestoreStep
{
    private readonly SimulationEngine engine;

    protected RestoreStep(SimulationEngine engine, RestoredWorld restored)
    {
        this.engine = engine;
        Restored = restored;
    }

    /// <summary>The entities, registries and options every step shares.</summary>
    protected RestoredWorld Restored { get; }

    protected World? world => engine.WorldUnlocked;
    protected EconomyContext? economy => engine.EconomyUnlocked;
    protected MapContext? mapContext => engine.MapContextUnlocked;
    protected long tick { get => engine.TickUnlocked; set => engine.SetTick(value); }
    protected SimulationClock clock => engine.ClockState;
    protected RelationshipIndex relationshipIndex => engine.RelationshipIndexUnlocked;
    protected RelationshipCache relationshipCache => engine.RelationshipCacheUnlocked;
    protected PregnancyIndex pregnancyIndex => engine.PregnancyIndexUnlocked;
    protected EmploymentIndex? employmentIndex => engine.EmploymentIndexUnlocked;
    protected RelationshipService? relationshipService => engine.RelationshipServiceUnlocked;
    protected GuardianshipService? guardianshipService => engine.GuardianshipServiceUnlocked;
    protected PregnancyService? pregnancyService => engine.PregnancyServiceUnlocked;
    protected TrustService? trustService => engine.TrustServiceUnlocked;
    protected InheritanceOptions inheritanceOptions => engine.InheritanceOptionsUnlocked;
    protected PlayerRegistry playerRegistry => engine.PlayerRegistryUnlocked;
    protected Genelife.Social.SocialGraphService socialGraph => engine.SocialGraphUnlocked;
    protected Genelife.Social.SocialPrivacyRegistry? socialPrivacy => engine.SocialPrivacyUnlocked;
    protected Genelife.Family.PlayerRelationshipService? playerRelationships => engine.PlayerRelationshipsUnlocked;
    protected RelationshipOptions relationshipOptions => engine.RelationshipOptionsUnlocked;
    protected ReproductionOptions reproductionOptions => engine.ReproductionOptionsUnlocked;
    protected FamilyHousingPolicy familyHousingPolicy => engine.FamilyHousingPolicyUnlocked;
    protected GuardianshipOptions guardianshipOptions => engine.GuardianshipOptionsUnlocked;
    protected SystemRegistry? systems => engine.SystemsUnlocked;
    protected Metrics metrics => engine.MetricsUnlocked;
    protected int RandomSeed { get => engine.RandomSeed; set => engine.RandomSeed = value; }
    protected MovementOptions MovementOptions => engine.MovementOptions;
    protected static readonly QueryDescription PlayerOwnedQuery =
        new QueryDescription().WithAll<PlayerControlled>();

    protected static ulong GetNetworkId(World world, Entity entity) => SimulationEngine.GetNetworkId(world, entity);
    protected void EmitMapGenerated(long eventTick) => engine.EmitMapGeneratedUnlocked(eventTick);
    protected void EmitAllMapBuildings(long eventTick) => engine.EmitAllMapBuildingsUnlocked(eventTick);
    protected void RebuildMovementRequests() => engine.RebuildMovementRequestsUnlocked();

    /// <summary>
    /// A housing owner is either a company or a household; both come from the restored maps.
    /// </summary>
    protected Entity ResolveHousingOwner(ulong networkId)
    {
        if (networkId == 0)
            return Entity.Null;
        if (Restored.Companies.TryGetValue(networkId, out var company))
            return company;
        if (Restored.Households.TryGetValue(networkId, out var household))
            return household;
        return Entity.Null;
    }

        protected TileCoord ResolveRestoredTile(PersistedGenos genos)
        {
            if (mapContext is null)
                return new TileCoord(genos.TileX, genos.TileY);

            var tile = genos.HasTilePosition
                ? new TileCoord(genos.TileX, genos.TileY)
                : mapContext.Options.ToTile(genos.X, genos.Y);

            if (!mapContext.Options.Bounds.Contains(tile) || !mapContext.Map.IsWalkable(tile))
                tile = MapSpawner.FindSpawn(mapContext, genos.NetworkId);

            return tile;
        }
}
