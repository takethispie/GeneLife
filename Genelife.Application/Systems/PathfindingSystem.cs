using Arch.Core;
using Arch.Core.Extensions;
using Genelife.Components.Map;
using Genelife.Map;
using Genelife.Application.Systems;

namespace Genelife.Application.Systems;

public sealed class PathfindingSystem : ISimulationSystem
{
    private readonly World world;
    private readonly WorldMap map;
    private readonly MovementIndex index;
    private readonly int budget;
    private readonly int maxIterationsPerTick;
    private readonly Action<Entity, TileCoord>? onRouteFailed;

    /// <param name="onRouteFailed">
    /// Called with the genos and the tile it could not route to, BEFORE the target is cleared. The engine
    /// uses it to answer a player whose walk was already acknowledged (GLF-69): without it this system
    /// dropped the target in silence and the last thing the player heard was "Walking.". Null in tests and
    /// in worlds with no player to answer; the clearing behaviour is the same either way.
    /// </param>
    public PathfindingSystem(
        World world,
        WorldMap map,
        MovementIndex index,
        int budget = 32,
        int maxIterationsPerTick = 16_384,
        Action<Entity, TileCoord>? onRouteFailed = null)
    {
        this.world = world;
        this.map = map;
        this.index = index;
        this.budget = Math.Max(1, budget);
        this.maxIterationsPerTick = Math.Max(this.budget, maxIterationsPerTick);
        this.onRouteFailed = onRouteFailed;
    }

    public string Name => "Pathfinding";
    public int Order => 35;
    public Cadence Cadence => Cadence.EveryTick;

    void ISimulationSystem.Update(in SimulationContext context) => Update();

    public void Update()
    {
        var remainingIterations = maxIterationsPerTick;

        foreach (var request in index.TakePending(budget))
        {
            if (remainingIterations <= 0)
                break;

            if (!world.IsAlive(request.Entity))
                continue;

            var limit = Math.Min(budget * 256, remainingIterations);
            var path = TilePathfinder.FindPath(map, request.Start, request.Target, limit, out var usedIterations);
            remainingIterations -= usedIterations;
            if (path is null)
            {
                onRouteFailed?.Invoke(request.Entity, request.Target);

                if (world.Has<MoveTarget>(request.Entity))
                {
                    var target = world.Get<MoveTarget>(request.Entity);
                    target.HasTarget = false;
                    world.Get<MoveTarget>(request.Entity) = target;
                }
                index.Clear(request.Entity);
                continue;
            }

            index.SetRoute(request.Entity, path);
            if (world.Has<MoveTarget>(request.Entity))
            {
                var target = world.Get<MoveTarget>(request.Entity);
                target.PathVersion = index.PathVersion;
                world.Get<MoveTarget>(request.Entity) = target;
            }
        }
    }
}
