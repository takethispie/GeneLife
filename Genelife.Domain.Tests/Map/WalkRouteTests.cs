using Arch.Core;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Components.Map;
using Genelife.Map;

namespace Genelife.UnitTests.Map;

/// <summary>
/// GLF-69: an unroutable walk is refused at admission, not announced and then dropped.
///
/// <para>These drive <see cref="WalkCommand"/> against a real <see cref="WorldMap"/> (a synthetic all-land
/// 128×128 grid with an optional full-height wall), so the route check is the production
/// <see cref="TilePathfinder"/> and the refusal is the same call the action path and the movement intent
/// both make.</para>
/// </summary>
public sealed class WalkRouteTests
{
    private static readonly int Cap = MovementOptions.Default.MaxPathLength;

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_open_walk_routes_and_an_unroutable_one_is_refused_at_admission()
    {
        var world = World.Create();
        var index = new MovementIndex();
        var map = OpenMap(wallAtX: 0);

        // West of the wall: the target at (10, 10) is on the other side and cannot be reached.
        var genos = world.Create(new TilePosition(new TileCoord(-10, 0)), new MoveTarget(new TileCoord(-5, 0), 1, 1));

        var refused = WalkCommand.TryStart(world, index, genos, new TileCoord(10, 10), mapVersion: 1, tick: 5, map);

        Assert.Equal(WalkStart.NoRoute, refused);
        Assert.False(index.HasRoute(genos));
        Assert.False(index.HasPending(genos));                    // nothing left for the pathfinder to drop
        Assert.False(world.Get<MoveTarget>(genos).HasTarget);     // and no half-started walk

        // Same genos, same map, a target on ITS side: a route, handed over now rather than queued.
        var started = WalkCommand.TryStart(world, index, genos, new TileCoord(-10, 20), mapVersion: 1, tick: 6, map);

        Assert.Equal(WalkStart.Started, started);
        Assert.True(index.HasRoute(genos));
        Assert.False(index.HasPending(genos));
        Assert.True(world.Get<MoveTarget>(genos).HasTarget);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Without_a_live_map_the_request_is_queued_exactly_as_before()
    {
        // Fixtures and mapless worlds cannot answer a route; they must keep the old asynchronous path.
        var world = World.Create();
        var index = new MovementIndex();
        var genos = world.Create(new TilePosition(new TileCoord(0, 0)), new MoveTarget(new TileCoord(9, 0), 1, 1));

        var started = WalkCommand.TryStart(world, index, genos, new TileCoord(9, 0), mapVersion: 1, tick: 7);

        Assert.Equal(WalkStart.Started, started);
        Assert.True(index.HasPending(genos));
        Assert.False(index.HasRoute(genos));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_target_beyond_the_length_cap_is_refused_without_a_search()
    {
        // 2,000 tiles is inside the cap; 5,000 is not. Both are checked by FindRoute, and the far one is
        // rejected by the Manhattan pre-check alone — which is why the live world's ~5,100-tile walk costs
        // no pathfinding work to refuse.
        var map = OpenMap(wallAtX: null, size: 8192);

        var inside = WalkCommand.FindRoute(map, new TileCoord(-500, 0), new TileCoord(500, 0));
        var outside = WalkCommand.FindRoute(map, new TileCoord(-2000, 0), new TileCoord(3000, 0));
        var offMap = WalkCommand.FindRoute(map, new TileCoord(0, 0), new TileCoord(60_000, 0));

        Assert.NotNull(inside);
        Assert.Equal(1_000, inside!.Count);
        Assert.Null(outside);
        Assert.Null(offMap);
        Assert.True(5_000 > Cap);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_dead_or_tileless_genos_is_unavailable_not_unroutable()
    {
        var world = World.Create();
        var index = new MovementIndex();
        var map = OpenMap(wallAtX: null);
        var noTile = world.Create(new Needs());

        Assert.Equal(WalkStart.Unavailable,
            WalkCommand.TryStart(world, index, noTile, new TileCoord(1, 1), mapVersion: 1, tick: 1, map));
    }

    /// <summary>An all-land world of <paramref name="size"/> tiles, optionally split by a full wall.</summary>
    private static WorldMap OpenMap(int? wallAtX, int size = 128)
    {
        var options = new MapOptions { MapId = "walk-test", Width = size, Height = size, Seed = 1 };
        var grid = TileGrid.Lazy(options.Bounds, tile => tile.X == wallAtX ? TileFlags.Water : TileFlags.Land);
        var generated = new GeneratedMap
        {
            Options = options,
            Tiles = grid,
            Lots = new List<MapLot>(),
            SpawnPoints = new List<TileCoord> { new(0, 0) },
            CanonicalSignature = "walk-test",
        };
        var map = new WorldMap();
        map.Load(generated, options.Version);
        return map;
    }
}
