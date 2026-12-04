using Arch.Core;
using Genelife.Components.Map;
using Genelife.Map;

namespace Genelife.Api.Services;

/// <summary>What starting a walk produced. <see cref="NoRoute"/> is an ANSWER, never a silent no-op.</summary>
public enum WalkStart : byte
{
    /// <summary>A route was found and handed to the movement index (with a live map), or requested for the
    /// pathfinder to resolve (with no map: a fixture, or a world that has no tiles).</summary>
    Started,

    /// <summary>
    /// No route to the target exists within <see cref="MovementOptions.MaxPathLength"/>. The walk is
    /// REFUSED at admission with this answer, so the player is never told "Walking." for a walk the
    /// pathfinder would then drop in silence (GLF-69).
    /// </summary>
    NoRoute,

    /// <summary>The genos cannot walk at all: dead, or without a tile position.</summary>
    Unavailable
}

/// <summary>
/// The ONE place a walk starts: set <see cref="MoveTarget"/> and get a route.
///
/// <para>
/// <c>MoveIntent</c> (the hub's movement command) and the action path's movement verbs
/// (<see cref="PlayerActionService"/>) both call this. GLF-26 exists because the dial would otherwise have
/// two commit paths and a client-side routing special case; this is the join, not a second mechanism —
/// <see cref="MovementIndex"/> still holds the route and <see cref="Genelife.Application.Systems.MovementSystem"/>
/// still walks it.
/// </para>
///
/// <para>
/// <b>A walk with a live map is routed NOW (GLF-69).</b> The pathfinder used to be asked asynchronously,
/// so admission answered "Walking." and <c>PathfindingSystem</c> could then fail to find a route and
/// clear the target in silence. Routing synchronously at admission makes an unroutable walk a refusal
/// with a code the client renders, before any answer claims the walk started. The cost is one A* call:
/// GLF-71 made it ~N+1 expansions for an N-tile route, and the unreachable case stops at the cap
/// (4,097 expansions), which is the same work the pathfinder would have done one tick later — moved
/// earlier, not added.
/// </para>
/// </summary>
public static class WalkCommand
{
    /// <summary>
    /// Starts a walk to <paramref name="target"/>. <paramref name="map"/> is the live world when there is
    /// one: it makes the route check synchronous (see the type's remarks). Without it the request goes to
    /// the pathfinder's queue exactly as before, which keeps fixtures and mapless worlds working.
    /// </summary>
    public static WalkStart TryStart(
        World world,
        MovementIndex index,
        Entity genos,
        TileCoord target,
        int mapVersion,
        long tick,
        WorldMap? map = null)
    {
        if (!world.IsAlive(genos) || !world.Has<TilePosition>(genos))
            return WalkStart.Unavailable;

        var current = world.Get<TilePosition>(genos).Tile;

        if (current == target)
        {
            ClearTarget(world, index, genos);
            return WalkStart.Started;
        }

        if (!world.Has<MovementState>(genos))
            world.Add(genos, new MovementState(MovementOptions.Default.PlayerSpeedTilesPerSecond));

        if (map is not null)
        {
            var route = FindRoute(map, current, target);
            if (route is null)
            {
                // Refuse, and leave no half-started walk behind: no target, no route, no pending request.
                ClearTarget(world, index, genos);
                return WalkStart.NoRoute;
            }

            // SetRoute bumps the path version, so the target is stamped AFTER it (as PathfindingSystem does).
            index.SetRoute(genos, route);
            SetTarget(world, genos, target, tick, index.PathVersion);
            return WalkStart.Started;
        }

        SetTarget(world, genos, target, tick, index.PathVersion);
        index.RequestPath(genos, current, target, mapVersion);
        return WalkStart.Started;
    }

    /// <summary>
    /// The route a walk would take, or null when the world cannot route it: off the map, a walled-off
    /// target, or further than <see cref="MovementOptions.MaxPathLength"/>. The Manhattan distance is
    /// checked first — a route is never shorter than it — so a target beyond the cap costs no search at
    /// all. This is the same call <see cref="TryStart"/> makes, so a catalogue that refuses a walk and a
    /// submission that starts one can never disagree about it.
    /// </summary>
    public static List<TileCoord>? FindRoute(WorldMap map, TileCoord from, TileCoord to)
    {
        var cap = MovementOptions.Default.MaxPathLength;
        if (!map.IsWalkable(from) || !map.IsWalkable(to))
            return null;
        if (from.ManhattanDistanceTo(to) > cap)
            return null;

        return TilePathfinder.FindPath(map, from, to, cap);
    }

    private static void SetTarget(World world, Entity genos, TileCoord target, long tick, int pathVersion)
    {
        var moveTarget = new MoveTarget(target, tick, pathVersion);
        if (world.Has<MoveTarget>(genos))
            world.Get<MoveTarget>(genos) = moveTarget;
        else
            world.Add(genos, moveTarget);
    }

    private static void ClearTarget(World world, MovementIndex index, Entity genos)
    {
        if (world.Has<MoveTarget>(genos))
        {
            var existing = world.Get<MoveTarget>(genos);
            existing.HasTarget = false;
            world.Get<MoveTarget>(genos) = existing;
        }

        index.Clear(genos);
    }
}
