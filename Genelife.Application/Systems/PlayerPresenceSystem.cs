using System.Collections.Concurrent;
using Arch.Core;
using Arch.Core.Extensions;
using Genelife.Components.Gen;

namespace Genelife.Application.Systems;

/// <summary>
/// Derives the per-entity <see cref="Absent"/> marker from the engine's
/// connected-player registry at the top of every tick, before needs decay runs.
///
/// Presence is POSITIVE: a player-owned genos is online only while its owner is in
/// the connected set, so a genos is absent by default — after a world load (nobody
/// is connected), for a player who has never connected, and for an heir attached to
/// an away player a few systems later in the same tick (PlayerLifecycleSystem),
/// which has no connect event of its own. Only <c>MarkPlayerConnected</c> puts an
/// owner in the set and only <c>MarkPlayerDisconnected</c> removes them, so the
/// marker is derived from one source instead of each call site remembering to set
/// it.
///
/// Order 81 places it after the early movement passes and before NeedsDecay (100),
/// so decay and the needs death gate (575) never observe a stale marker.
/// </summary>
public sealed class PlayerPresenceSystem : ISimulationSystem
{
    private static readonly QueryDescription OwnedQuery =
        new QueryDescription().WithAll<PlayerControlled>();

    private readonly World world;
    private readonly ConcurrentDictionary<string, byte> connectedPlayers;

    // Hoisted so Update() allocates nothing in the steady state: a lambda written
    // inside Update would capture `owned` and allocate a fresh closure per tick.
    private readonly List<Entity> owned = new(64);
    private readonly ForEachWithEntity<PlayerControlled> collect;

    public PlayerPresenceSystem(World world, ConcurrentDictionary<string, byte> connectedPlayers)
    {
        this.world = world;
        this.connectedPlayers = connectedPlayers;
        collect = (Entity entity, ref PlayerControlled _) => owned.Add(entity);
    }

    public string Name => "PlayerPresence";
    public int Order => 81;
    public Cadence Cadence => Cadence.EveryTick;

    void ISimulationSystem.Update(in SimulationContext context) => Update(context.Tick);

    public void Update(long tick)
    {
        // Collect first: adding/removing a component is a structural change and must
        // not happen while a query is iterating.
        var entities = owned;
        entities.Clear();
        world.Query(in OwnedQuery, collect);

        for (var i = 0; i < entities.Count; i++)
        {
            var entity = entities[i];
            if (!world.IsAlive(entity) || !world.Has<PlayerControlled>(entity))
                continue;

            var playerId = world.Get<PlayerControlled>(entity).PlayerId;

            // A genos with no owner id is a degenerate case that predates this
            // marker. Treat it as present so it keeps the old behaviour (decays,
            // no AI) instead of freezing it forever.
            var absent = !string.IsNullOrWhiteSpace(playerId)
                && !connectedPlayers.ContainsKey(playerId);

            if (absent)
            {
                if (!world.Has<Absent>(entity))
                    world.Add(entity, new Absent(tick));
            }
            else if (world.Has<Absent>(entity))
            {
                world.Remove<Absent>(entity);
            }
        }
    }
}
