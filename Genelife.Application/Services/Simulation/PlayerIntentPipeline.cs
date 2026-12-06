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
/// The player-intent drain: queued intents are applied to the world and their
/// waiting commands answered, and lifecycle events are observed to raise the notices
/// the client drains.
/// <para>
/// Assumes the caller holds the engine lock: every member is invoked from a
/// <c>SimulationEngine</c> lock scope, and this class never takes the lock itself.
/// </para>
/// </summary>
internal sealed class PlayerIntentPipeline
{
    private readonly SimulationEngine engine;

    public PlayerIntentPipeline(SimulationEngine engine) => this.engine = engine;

    private World? world => engine.WorldUnlocked;
    private EconomyContext? economy => engine.EconomyUnlocked;
    private long tick => engine.TickUnlocked;
    private SimulationClock clock => engine.ClockState;
    private NetworkIdRegistry networkIds => engine.NetworkIdsUnlocked;
    private PlayerRegistry playerRegistry => engine.PlayerRegistryUnlocked;
    private PlayerActionService? playerActions => engine.PlayerActionsUnlocked;
    private MovementIndex? movementIndex => engine.MovementIndexUnlocked;
    private RelationshipIndex relationshipIndex => engine.RelationshipIndexUnlocked;
    private MapContext? mapContext => engine.MapContextUnlocked;
    private Genelife.Social.VenueService? venueService => engine.VenuesUnlocked;
    private NewbornFactory? newbornFactory => engine.NewbornFactoryUnlocked;
    private ICommandQueue? commandQueue => engine.CommandQueueUnlocked;

    private ConcurrentQueue<PlayerLifecycleNotice> playerLifecycleNotices => engine.PlayerLifecycleNoticesUnlocked;
    private ConcurrentDictionary<Guid, PlayerCommandResult> playerCommandResults => engine.PlayerCommandResultsUnlocked;
    private ConcurrentDictionary<string, ConcurrentQueue<PlayerCommandResult>> playerCommandAudit => engine.PlayerCommandAuditUnlocked;
    private ConcurrentDictionary<string, byte> disconnectedPlayers => engine.DisconnectedPlayersUnlocked;
    private Dictionary<string, long> lastIntentSequence => engine.LastIntentSequenceUnlocked;
    private MovementOptions MovementOptions => engine.MovementOptions;

    private const int MaxAuditRowsPerPlayer = SimulationEngine.MaxAuditRowsPerPlayer;

    private void EnqueueActionCatalogueNotice(string playerId) => engine.EnqueueActionCatalogueNoticeForIntent(playerId);
    private void RejectIntent(string playerId, long sequence, string code, string message) => engine.RejectIntentForIntent(playerId, sequence, code, message);
    private string? GetOwnerPlayerId(Entity entity) => engine.GetOwnerPlayerId(entity);

    private Entity ResolvePlayerGenos(string playerId, ulong networkId) => engine.ResolvePlayerGenosForIntent(playerId, networkId);
    private void ReleasePlayerCommand(string playerId) => engine.ReleasePlayerCommand(playerId);

    public void ApplyPlayerAction(PlayerActionIntent intent)
    {
        if (string.IsNullOrWhiteSpace(intent.PlayerId) || intent.CommandId == Guid.Empty)
            return;

        try
        {
            if (playerCommandResults.ContainsKey(intent.CommandId))
                return;
            if (disconnectedPlayers.ContainsKey(intent.PlayerId))
            {
                CompletePlayerCommand(intent, PlayerCommandStatus.Rejected, "disconnected",
                    "The player disconnected before the action was applied.", applied: false);
                return;
            }

            if (lastIntentSequence.TryGetValue(intent.PlayerId, out var last) &&
                intent.Sequence > 0 && intent.Sequence <= last)
            {
                CompletePlayerCommand(intent, PlayerCommandStatus.Superseded, "stale_sequence",
                    "Intent sequence is stale.", applied: false);
                return;
            }
            if (intent.Sequence > 0)
                lastIntentSequence[intent.PlayerId] = intent.Sequence;

            if (playerActions is null)
            {
                CompletePlayerCommand(intent, PlayerCommandStatus.Rejected, "world_not_ready",
                    "The world is not ready yet.", applied: false);
                return;
            }

            var genos = ResolvePlayerGenos(intent.PlayerId, intent.GenosNetworkId);
            if (genos != Entity.Null && world.Has<NetworkId>(genos))
                intent = intent with { GenosNetworkId = world.Get<NetworkId>(genos).Value };
            var result = playerActions.Apply(intent.PlayerId, genos, intent.Kind, intent.Payload, tick);
            CompletePlayerCommand(
                intent,
                result.Applied ? PlayerCommandStatus.Applied : PlayerCommandStatus.Rejected,
                result.Code,
                result.Message,
                applied: result.Applied);
        }
        finally
        {
            ReleasePlayerCommand(intent.PlayerId);
        }
    }

    public void CompletePlayerCommand(
        PlayerActionIntent intent,
        PlayerCommandStatus status,
        string? code,
        string? message,
        bool applied)
    {
        var result = new PlayerCommandResult(
            intent.CommandId,
            intent.PlayerId,
            intent.Kind,
            status,
            code,
            message,
            tick);

        playerCommandResults[intent.CommandId] = result;
        var queue = playerCommandAudit.GetOrAdd(
            intent.PlayerId,
            _ => new ConcurrentQueue<PlayerCommandResult>());
        queue.Enqueue(result);
        while (queue.Count > MaxAuditRowsPerPlayer && queue.TryDequeue(out _))
        {
        }

        if (applied)
        {
            playerRegistry.RecordCommand();
            EnqueueActionCatalogueNotice(intent.PlayerId);
        }

        economy?.Emit(new PlayerCommandApplied(
            intent.CommandId,
            intent.PlayerId,
            intent.GenosNetworkId,
            intent.Kind.ToString(),
            status.ToString(),
            code,
            tick));

        if (status != PlayerCommandStatus.Applied)
            RejectIntent(intent.PlayerId, intent.Sequence, code ?? "rejected", message ?? "Command rejected.");
    }

    /// <summary>
    /// A route the pathfinder could not find for a PLAYER's walk (GLF-69). Admission had already answered
    /// that command "Walking.", so this RE-ANSWERS the same command id: <c>GET /api/player/actions/{id}</c>
    /// now reports a rejection with the closed set's <c>out_of_range</c> code (the client renders that as
    /// its <c>not_here</c> reason), and the audit row moves with it. Nobody asked an NPC to walk, so an
    /// NPC's failure stays the silent clear it always was — the silence was only ever a defect when
    /// someone had been told the walk started.
    ///
    /// <para>The command is found from the player's audit: the most recent walk verb that was APPLIED and
    /// has not been superseded by a newer answer. A hub <c>MoveIntent</c> carries no command id of its own
    /// (it is answered by <c>IntentRejected</c> at admission), so a late failure of one has nothing to
    /// re-answer here.</para>
    /// </summary>
    public void OnPlayerRouteFailed(Entity genos)
    {
        var playerId = GetOwnerPlayerId(genos);
        if (string.IsNullOrWhiteSpace(playerId))
            return;
        if (!playerCommandAudit.TryGetValue(playerId, out var rows))
            return;

        var walk = rows.LastOrDefault(row =>
            row.Kind is PlayerActionKind.GoHome or PlayerActionKind.GoToWork);
        if (walk is null || walk.Status != PlayerCommandStatus.Applied)
            return;

        var answer = new PlayerCommandResult(
            walk.CommandId,
            playerId,
            walk.Kind,
            PlayerCommandStatus.Rejected,
            PlayerRefusal.OutOfRange.WireCode(),
            "There is no way to walk there.",
            tick);

        playerCommandResults[walk.CommandId] = answer;
        rows.Enqueue(answer);
        while (rows.Count > MaxAuditRowsPerPlayer && rows.TryDequeue(out _))
        {
        }

        economy?.Emit(new PlayerCommandApplied(
            walk.CommandId,
            playerId,
            world is not null && world.Has<NetworkId>(genos) ? world.Get<NetworkId>(genos).Value : 0UL,
            walk.Kind.ToString(),
            answer.Status.ToString(),
            answer.Code,
            tick));

        // The target itself is cleared by the caller (PathfindingSystem); this only answers the player.
    }

    public void ApplyMoveIntent(MoveIntent intent)
    {
        if (world is null || mapContext is null || movementIndex is null)
        {
            RejectIntent(intent.PlayerId, intent.Sequence, "world_not_ready", "The world is not ready yet");
            return;
        }
        if (string.IsNullOrWhiteSpace(intent.PlayerId))
            return;

        if (lastIntentSequence.TryGetValue(intent.PlayerId, out var last) && intent.Sequence > 0 && intent.Sequence <= last)
        {
            RejectIntent(intent.PlayerId, intent.Sequence, "stale_sequence", "Intent sequence is stale");
            return;
        }
        if (intent.Sequence > 0)
            lastIntentSequence[intent.PlayerId] = intent.Sequence;

        var genos = ResolvePlayerGenos(intent.PlayerId, intent.GenosNetworkId);
        if (genos == Entity.Null || !world.IsAlive(genos) || world.Has<Dead>(genos))
        {
            RejectIntent(intent.PlayerId, intent.Sequence, "genos_not_found", "Your genos is not available");
            return;
        }

        var owner = world.Has<PlayerControlled>(genos) ? world.Get<PlayerControlled>(genos).PlayerId : null;
        if (!string.Equals(owner, intent.PlayerId, StringComparison.Ordinal))
        {
            RejectIntent(intent.PlayerId, intent.Sequence, "not_owner", "You do not control that genos");
            return;
        }

        var target = intent.TargetTileX.HasValue && intent.TargetTileY.HasValue
            ? new TileCoord(intent.TargetTileX.Value, intent.TargetTileY.Value)
            : mapContext.Options.ToTile(intent.X, intent.Y);

        if (!mapContext.Options.Bounds.Contains(target))
        {
            RejectIntent(intent.PlayerId, intent.Sequence, "out_of_bounds", "That tile is outside the map");
            return;
        }

        if (!mapContext.Map.IsWalkable(target))
        {
            RejectIntent(intent.PlayerId, intent.Sequence, "blocked", "That tile is blocked");
            return;
        }

        var current = world.Has<TilePosition>(genos)
            ? world.Get<TilePosition>(genos).Tile
            : mapContext.Options.ToTile(
                world.Has<Location>(genos) ? world.Get<Location>(genos).Position.X : 0f,
                world.Has<Location>(genos) ? world.Get<Location>(genos).Position.Y : 0f);

        if (!mapContext.Options.Bounds.Contains(current) || !mapContext.Map.IsWalkable(current))
        {
            current = MapSpawner.FindSpawn(mapContext, world.Has<NetworkId>(genos) ? world.Get<NetworkId>(genos).Value : 0);
            MapSpawner.PlaceGenosAt(world, genos, mapContext, current);
        }

        // The walk itself starts in WalkCommand: the action path's movement verbs reach the same call, so
        // the dial has one commit path for a walk (GLF-26). With the live map the route is resolved HERE,
        // so a target the pathfinder cannot reach is refused at admission instead of being announced and
        // then dropped (GLF-69); `blocked` is the engine's existing code for "the way is not there".
        var start = WalkCommand.TryStart(world, movementIndex, genos, target, mapContext.Version, tick, mapContext.Map);
        if (start == WalkStart.NoRoute)
            RejectIntent(intent.PlayerId, intent.Sequence, "blocked", "There is no way to walk there");
        else if (start == WalkStart.Unavailable)
            RejectIntent(intent.PlayerId, intent.Sequence, "genos_not_found", "Your genos is not available");
    }

    public void ApplyUseBuildingIntent(UseBuildingIntent intent)
    {
        if (world is null || mapContext is null)
        {
            RejectIntent(intent.PlayerId, intent.Sequence, "world_not_ready", "The world is not ready yet");
            return;
        }
        if (string.IsNullOrWhiteSpace(intent.PlayerId))
            return;

        if (lastIntentSequence.TryGetValue(intent.PlayerId, out var last) && intent.Sequence > 0 && intent.Sequence <= last)
        {
            RejectIntent(intent.PlayerId, intent.Sequence, "stale_sequence", "Intent sequence is stale");
            return;
        }
        if (intent.Sequence > 0)
            lastIntentSequence[intent.PlayerId] = intent.Sequence;

        if (!networkIds.TryGetEntity(new NetworkId(intent.BuildingNetworkId), out var building) ||
            !world.IsAlive(building))
        {
            RejectIntent(intent.PlayerId, intent.Sequence, "building_not_found", "That building no longer exists");
            return;
        }
        if (!world.Has<Placement>(building))
        {
            RejectIntent(intent.PlayerId, intent.Sequence, "building_not_found", "That building has no placement");
            return;
        }

        var genos = ResolvePlayerGenos(intent.PlayerId, intent.GenosNetworkId);
        if (genos == Entity.Null || !world.IsAlive(genos) || world.Has<Dead>(genos))
        {
            RejectIntent(intent.PlayerId, intent.Sequence, "genos_not_found", "Your genos is not available");
            return;
        }
        var owner = world.Has<PlayerControlled>(genos) ? world.Get<PlayerControlled>(genos).PlayerId : null;
        if (!string.Equals(owner, intent.PlayerId, StringComparison.Ordinal))
        {
            RejectIntent(intent.PlayerId, intent.Sequence, "not_owner", "You do not control that genos");
            return;
        }

        var placement = world.Get<Placement>(building);
        if (world.Get<TilePosition>(genos).Tile.ChebyshevDistanceTo(placement.Entry) > 1)
        {
            RejectIntent(intent.PlayerId, intent.Sequence, "out_of_range", "Walk to the entrance first");
            return;
        }

        if (!UseBuildingCommand.TryEnter(
                world,
                intent.PlayerId,
                genos,
                building,
                venueService,
                movementIndex,
                playerActions is null ? null : playerActions.RecordWorkPresence,
                tick,
                out var refusalCode,
                out var refusalMessage))
        {
            RejectIntent(
                intent.PlayerId,
                intent.Sequence,
                refusalCode ?? "role_not_allowed",
                refusalMessage ?? "You cannot use this building");
        }
    }
}
