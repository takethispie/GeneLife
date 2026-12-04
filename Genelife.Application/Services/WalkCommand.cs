using Arch.Core;
using Genelife.Components.Map;
using Genelife.Map;

namespace Genelife.Api.Services;

/// <summary>
/// The ONE place a walk starts: set <see cref="MoveTarget"/> and ask the pathfinder for a route.
///
/// <para>
/// <c>MoveIntent</c> (the hub's movement command) and the action path's movement verbs
/// (<see cref="PlayerActionService"/>) both call this. GLF-26 exists because the dial would otherwise have
/// two commit paths and a client-side routing special case; this is the join, not a second mechanism —
/// <see cref="MovementIndex"/> still resolves the route and <see cref="Genelife.Application.Systems.MovementSystem"/>
/// still walks it.
/// </para>
/// </summary>
public static class WalkCommand
{
    /// <summary>
    /// Starts a walk to <paramref name="target"/> and returns false only when the genos cannot hold a walk
    /// (dead, or without a tile position). A walk to the tile the genos already stands on clears the
    /// target instead of requesting a path, exactly as <c>MoveIntent</c> always has.
    /// </summary>
    public static bool TryStart(
        World world,
        MovementIndex index,
        Entity genos,
        TileCoord target,
        int mapVersion,
        long tick)
    {
        if (!world.IsAlive(genos) || !world.Has<TilePosition>(genos))
            return false;

        var current = world.Get<TilePosition>(genos).Tile;

        if (current == target)
        {
            if (world.Has<MoveTarget>(genos))
            {
                var existing = world.Get<MoveTarget>(genos);
                existing.HasTarget = false;
                world.Get<MoveTarget>(genos) = existing;
            }

            index.Clear(genos);
            return true;
        }

        if (!world.Has<MovementState>(genos))
            world.Add(genos, new MovementState(MovementOptions.Default.PlayerSpeedTilesPerSecond));

        var moveTarget = new MoveTarget(target, tick, index.PathVersion);
        if (world.Has<MoveTarget>(genos))
            world.Get<MoveTarget>(genos) = moveTarget;
        else
            world.Add(genos, moveTarget);

        index.RequestPath(genos, current, target, mapVersion);
        return true;
    }
}
