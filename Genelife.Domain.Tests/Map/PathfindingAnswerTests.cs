using Arch.Core;
using Genelife.Application.Systems;
using Genelife.Components.Gen;
using Genelife.Components.Map;
using Genelife.Map;

namespace Genelife.UnitTests.Map;

/// <summary>
/// GLF-69's second half: a LATE route failure is reported, not silent.
///
/// <para>Admission now routes player walks synchronously (<see cref="WalkRouteTests"/>), but a walk can
/// still fail later — a map edit invalidates the route and the index re-requests it. When that happens
/// <see cref="PathfindingSystem"/> still clears the target (the walk cannot continue either way), but it
/// first tells its caller, which is how the engine re-answers the player's command id instead of leaving
/// "Walking." as the last word. An NPC has nobody to tell, so the callback is simply null for them.</para>
/// </summary>
public sealed class PathfindingAnswerTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_failed_route_is_reported_before_the_target_is_cleared()
    {
        var world = World.Create();
        var map = OpenMap(wallAtX: 0);
        var index = new MovementIndex();
        var genos = world.Create(
            new TilePosition(new TileCoord(-10, 0)),
            new MoveTarget(new TileCoord(10, 0), 1, 1),
            new NetworkId(1));
        index.RequestPath(genos, new TileCoord(-10, 0), new TileCoord(10, 0), mapVersion: 1);

        var reported = new List<TileCoord>();
        var system = new PathfindingSystem(
            world, map, index, budget: 8, maxIterationsPerTick: 16_384,
            onRouteFailed: (entity, target) =>
            {
                // The target is still there when the answer is given: the caller sees the failure, then
                // the clearing happens.
                Assert.True(world.Get<MoveTarget>(entity).HasTarget);
                reported.Add(target);
            });

        system.Update();

        Assert.Equal(new[] { new TileCoord(10, 0) }, reported);
        Assert.False(world.Get<MoveTarget>(genos).HasTarget);      // still cleared — the walk cannot continue
        Assert.False(index.HasRoute(genos));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_successful_route_reports_nothing()
    {
        var world = World.Create();
        var map = OpenMap(wallAtX: null);
        var index = new MovementIndex();
        var genos = world.Create(
            new TilePosition(new TileCoord(0, 0)),
            new MoveTarget(new TileCoord(10, 0), 1, 1),
            new NetworkId(1));
        index.RequestPath(genos, new TileCoord(0, 0), new TileCoord(10, 0), mapVersion: 1);

        var reported = 0;
        var system = new PathfindingSystem(
            world, map, index, budget: 8, maxIterationsPerTick: 16_384,
            onRouteFailed: (_, _) => reported++);

        system.Update();

        Assert.Equal(0, reported);
        Assert.True(index.HasRoute(genos));
    }

    private static WorldMap OpenMap(int? wallAtX, int size = 128)
    {
        var options = new MapOptions { MapId = "answer-test", Width = size, Height = size, Seed = 1 };
        var grid = TileGrid.Lazy(options.Bounds, tile => tile.X == wallAtX ? TileFlags.Water : TileFlags.Land);
        var generated = new GeneratedMap
        {
            Options = options,
            Tiles = grid,
            Lots = new List<MapLot>(),
            SpawnPoints = new List<TileCoord> { new(0, 0) },
            CanonicalSignature = "answer-test",
        };
        var map = new WorldMap();
        map.Load(generated, options.Version);
        return map;
    }
}
