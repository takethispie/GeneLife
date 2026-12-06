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
/// A player's genos identity and spawn: resolving the genos bound to a player and
/// its tile, creating one when the world has none, and the respawn-as-child path.
/// <para>
/// Assumes the caller holds the engine lock: every member is invoked from a
/// <c>SimulationEngine</c> lock scope, and this class never takes the lock itself.
/// </para>
/// </summary>
internal sealed class PlayerIdentity
{
    private readonly SimulationEngine engine;

    public PlayerIdentity(SimulationEngine engine) => this.engine = engine;

    private World? world => engine.WorldUnlocked;
    private EconomyContext? economy => engine.EconomyUnlocked;
    private long tick => engine.TickUnlocked;
    private NetworkIdRegistry networkIds => engine.NetworkIdsUnlocked;
    private PlayerRegistry playerRegistry => engine.PlayerRegistryUnlocked;
    private MapContext? mapContext => engine.MapContextUnlocked;
    private MovementIndex? movementIndex => engine.MovementIndexUnlocked;
    private SimulationClock clock => engine.ClockState;

    private void Emit(object @event) => engine.Emit(@event);
    private bool isRunning => engine.IsRunningUnlocked;
    private NewbornFactory? newbornFactory => engine.NewbornFactoryUnlocked;
    private MovementOptions MovementOptions => engine.MovementOptions;
    private System.Collections.Concurrent.ConcurrentDictionary<string, byte> disconnectedPlayers => engine.DisconnectedPlayersUnlocked;
    private PregnancyIndex pregnancyIndex => engine.PregnancyIndexUnlocked;

    private static ulong GetNetworkId(World world, Entity entity) => SimulationEngine.GetNetworkId(world, entity);

    public Entity ResolvePlayerGenos(string playerId, ulong networkId)    {
        if (world is null)
            return Entity.Null;
        if (networkId != 0 && networkIds.TryGetEntity(new NetworkId(networkId), out var entity))
            return entity;

        var found = Entity.Null;
        var query = new QueryDescription().WithAll<PlayerControlled, NetworkId>();
        world.Query(in query, (Entity candidate, ref PlayerControlled controlled, ref NetworkId _) =>
        {
            if (found == Entity.Null
                && string.Equals(controlled.PlayerId, playerId, StringComparison.Ordinal)
                && !world.Has<Dead>(candidate))
                found = candidate;
        });
        return found;
    }

    public ulong GetPlayerGenosNetworkId(string playerId)
    {
        if (world is null || string.IsNullOrWhiteSpace(playerId))
            return 0;
        var genos = ResolvePlayerGenos(playerId, 0);
        return genos != Entity.Null && world.IsAlive(genos) && world.Has<NetworkId>(genos)
            ? world.Get<NetworkId>(genos).Value
            : 0;
    }

    public TileCoord? GetPlayerTile(string playerId)
    {
        if (world is null || mapContext is null || string.IsNullOrWhiteSpace(playerId))
            return null;

        var genos = ResolvePlayerGenos(playerId, 0);
        if (genos == Entity.Null || !world.IsAlive(genos) || world.Has<Dead>(genos))
            return null;

        if (world.Has<TilePosition>(genos))
            return world.Get<TilePosition>(genos).Tile;

        if (world.Has<Location>(genos))
        {
            var location = world.Get<Location>(genos).Position;
            return mapContext.Options.ToTile(location.X, location.Y);
        }

        return null;
    }

    /// <summary>
    /// Creates a player-controlled genos for a new browser player when the world is
    /// running and the player does not already own a living genos. Returns the
    /// player's genos network id, or 0 when no genos could be created.
    /// </summary>
    public ulong EnsurePlayerGenos(string playerId)
    {
        if (!isRunning || world is null || string.IsNullOrWhiteSpace(playerId))
            return 0;

        if (playerRegistry.TryGet(playerId, out var known))
        {
            if (known.AwaitingContinuation || known.Observer)
                return 0;

            // A reconnect can arrive after death but before the lifecycle
            // system's next cadence. Never mint a replacement genos here.
            if (known.ControlledGenos != Entity.Null &&
                world.IsAlive(known.ControlledGenos) &&
                world.Has<Dead>(known.ControlledGenos))
            {
                known.AwaitingContinuation = true;
                known.LastGenosNetworkId = world.Has<NetworkId>(known.ControlledGenos)
                    ? world.Get<NetworkId>(known.ControlledGenos).Value
                    : 0;
                if (world.Has<GenName>(known.ControlledGenos))
                    known.LastGenosName = world.Get<GenName>(known.ControlledGenos).Name;
                if (world.Has<Alive>(known.ControlledGenos))
                    known.LastGenosAge = world.Get<Alive>(known.ControlledGenos).Age;
                if (known.LastGenosTraits is null && world.Has<Traits>(known.ControlledGenos))
                    known.LastGenosTraits = world.Get<Traits>(known.ControlledGenos);
                return 0;
            }
        }

        var existing = ResolvePlayerGenos(playerId, 0);
        if (existing != Entity.Null && world.IsAlive(existing) && !world.Has<Dead>(existing))
        {
            RegisterPlayerGenos(playerId, existing);
            return world.Has<NetworkId>(existing) ? world.Get<NetworkId>(existing).Value : 0;
        }

        var entity = CreateContinuationGenos(playerId);
        if (entity is null)
            return 0;

        return world.Has<NetworkId>(entity.Value) ? world.Get<NetworkId>(entity.Value).Value : 0;
    }

    /// <summary>
    /// Creates a grown child of the player's last genos, transfers control to it,
    /// and returns the new identity. Only valid while the profile is awaiting a
    /// continuation decision.
    /// </summary>
    public PlayerRespawnStatus RespawnPlayerAsChild(string playerId)
    {
        if (!isRunning || world is null || economy is null || newbornFactory is null)
            return RespawnFailed("world_not_ready", "The world is not ready yet.");
        if (string.IsNullOrWhiteSpace(playerId) || !playerRegistry.TryGet(playerId, out var profile))
            return RespawnFailed("player_not_found", "Player not found.");
        if (profile.Observer || profile.ContinuationPolicy == PlayerContinuationPolicy.Observer)
            return RespawnFailed("observer", "Observers cannot respawn.");
        if (!profile.AwaitingContinuation)
            return RespawnFailed("not_awaiting", "Your genos is still alive.");

        var parent = Entity.Null;
        if (profile.LastGenosNetworkId != 0 &&
            networkIds.TryGetEntity(new NetworkId(profile.LastGenosNetworkId), out var parentEntity) &&
            world.IsAlive(parentEntity))
        {
            parent = parentEntity;
        }

        if (parent != Entity.Null && !world.Has<Dead>(parent))
            return RespawnFailed("not_dead", "The previous genos is still alive.");

        // The normal path: a child was created at death while the parent
        // entity was still alive, so the family edge already exists.
        if (profile.PendingRespawnGenosNetworkId != 0 &&
            networkIds.TryGetEntity(new NetworkId(profile.PendingRespawnGenosNetworkId), out var pending) &&
            world.IsAlive(pending) &&
            !world.Has<Dead>(pending))
        {
            return AttachRespawnChild(playerId, profile, pending);
        }

        profile.PendingRespawnGenosNetworkId = 0;

        if (profile.LastGenosName is null && profile.LastGenosTraits is null && parent == Entity.Null)
            return RespawnFailed("no_parent", "No previous genos is available to continue.");

        if (profile.LastGenosName is null && parent != Entity.Null && world.Has<GenName>(parent))
            profile.LastGenosName = world.Get<GenName>(parent).Name;
        if (profile.LastGenosAge == 0 && parent != Entity.Null && world.Has<Alive>(parent))
            profile.LastGenosAge = world.Get<Alive>(parent).Age;

        var household = Entity.Null;
        if (profile.LastGenosHouseholdNetworkId != 0 &&
            networkIds.TryGetEntity(new NetworkId(profile.LastGenosHouseholdNetworkId), out var householdEntity) &&
            world.IsAlive(householdEntity) &&
            economy.Housing.MemberCount(householdEntity) > 0)
        {
            household = householdEntity;
        }

        var parentTraits = profile.LastGenosTraits;
        if (parentTraits is null && parent != Entity.Null && world.Has<Traits>(parent))
            parentTraits = world.Get<Traits>(parent);

        var age = economy.Life.Policy.WorkStartAge;
        var child = newbornFactory.CreateChild(parent, parentTraits, household, age, tick);
        var childNetworkId = world.Has<NetworkId>(child.Entity)
            ? world.Get<NetworkId>(child.Entity).Value
            : 0;

        economy.Emit(new ChildBorn(
            childNetworkId,
            profile.LastGenosNetworkId,
            0,
            household != Entity.Null ? GetNetworkId(world, household) : 0,
            tick));
        var childTraits = world.Has<Traits>(child.Entity)
            ? TraitsPayload.From(world.Get<Traits>(child.Entity),
                Genelife.Appearance.AppearanceDescriptor.CurrentVersion)
            : null;
        // P1n: the player's pointer at the child it is waiting on, which neither of the child's own facts states.
        economy.Emit(new PlayerRespawnChildCreated(
            playerId,
            profile.LastGenosNetworkId,
            childNetworkId,
            tick));
        economy.Emit(new BirthRecorded(childNetworkId, 0, child.Name, tick, childTraits));

        return AttachRespawnChild(playerId, profile, child.Entity);
    }

    public PlayerRespawnStatus AttachRespawnChild(
        string playerId,
        PlayerProfile profile,
        Entity child)
    {
        var childNetworkId = world!.Has<NetworkId>(child)
            ? world.Get<NetworkId>(child).Value
            : 0;
        var childName = world.Has<GenName>(child) ? world.Get<GenName>(child).Name : null;
        var age = world.Has<Alive>(child) ? world.Get<Alive>(child).Age : 0;

        if (mapContext is not null)
            PlayerSpawnService.PlaceAt(world, child, economy!.Housing, mapContext, childNetworkId);
        if (!world.Has<MovementState>(child))
            world.Add(child, new MovementState(MovementOptions.PlayerSpeedTilesPerSecond));

        if (world.Has<PlayerControlled>(child))
            world.Get<PlayerControlled>(child) = new PlayerControlled(playerId);
        else
            world.Add(child, new PlayerControlled(playerId));

        var previousGenosId = profile.LastGenosNetworkId;
        profile.Observer = false;
        playerRegistry.AttachGenos(profile, child);
        profile.LastGenosNetworkId = childNetworkId;
        profile.PendingRespawnGenosNetworkId = 0;
        profile.LastGenosName = null;
        profile.LastGenosAge = 0;
        profile.LastGenosTraits = null;
        profile.LastGenosHouseholdNetworkId = 0;
        profile.LastGenosDeathTick = 0;
        playerRegistry.RecordContinuation();

        economy!.Emit(new PlayerContinuationApplied(
            playerId,
            previousGenosId,
            childNetworkId,
            "child",
            null,
            tick,
            childName));

        return new PlayerRespawnStatus(
            true, null, null, childNetworkId, previousGenosId, childName, age);
    }

    private static PlayerRespawnStatus RespawnFailed(string code, string message) =>
        new(false, code, message, 0, 0, null, 0);

    public Entity? CreateContinuationGenos(string playerId)
    {
        if (!isRunning || world is null || economy is null)
            return null;

        var repository = new GenosRepository(world, networkIds, economy, mapContext);
        var name = playerId.Length > 20 ? $"Player-{playerId[..20]}" : $"Player-{playerId}";
        var networkId = repository.Add(name, 25, playerId);
        if (!networkIds.TryGetEntity(networkId, out var entity) || !world.IsAlive(entity))
        {
            Emit(new GenosCreated(networkId.Value, name, 25, null, tick));
            return null;
        }

        // P1c: the creation fact states the traits the repository generated.
        var traits = world.Has<Traits>(entity)
            ? TraitsPayload.From(world.Get<Traits>(entity),
                Genelife.Appearance.AppearanceDescriptor.CurrentVersion)
            : null;
        Emit(new GenosCreated(networkId.Value, name, 25, traits, tick));

        RegisterPlayerGenos(playerId, entity);
        return entity;
    }

    public void RegisterPlayerGenos(string playerId, Entity entity)
    {
        if (world is null || !world.IsAlive(entity))
            return;

        var isNew = !playerRegistry.TryGet(playerId, out _);
        var profile = playerRegistry.GetOrCreate(playerId, entity, tick);
        profile.LastGenosNetworkId = world.Has<NetworkId>(entity) ? world.Get<NetworkId>(entity).Value : 0;
        profile.Observer = false;
        disconnectedPlayers.TryRemove(playerId, out _);

        if (isNew)
        {
            Emit(new PlayerProfileCreated(profile.LastGenosNetworkId, playerId, tick));

            // GLF-61: a first life is minted WITH its starting state (wallet, home with a pantry, and
            // a seat), in the one place a life is minted and only when the profile is new. A reconnect,
            // an heir continuation and a restore all find an existing profile and emit nothing here; and
            // PlayerOnboarding refuses a life that already owns a wallet, household or job, so the two
            // guards independently make a second grant impossible.
            if (economy is not null)
                new PlayerOnboarding(world, economy, networkIds, mapContext).TryOnboard(playerId, entity, tick);
        }
    }

    public void EnsurePlayerSpawn(string playerId)
    {
        if (world is null || economy is null || mapContext is null)
            return;

        var genos = ResolvePlayerGenos(playerId, 0);
        if (genos == Entity.Null || !world.IsAlive(genos))
            return;

        RegisterPlayerGenos(playerId, genos);

        if (world.Has<TilePosition>(genos) && mapContext.Map.IsWalkable(world.Get<TilePosition>(genos).Tile))
            return;

        var networkId = world.Has<NetworkId>(genos) ? world.Get<NetworkId>(genos).Value : 0;
        PlayerSpawnService.PlaceAt(world, genos, economy.Housing, mapContext, networkId);
        if (!world.Has<MovementState>(genos))
            world.Add(genos, new MovementState(MovementOptions.PlayerSpeedTilesPerSecond));
    }
}
