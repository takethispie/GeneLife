using Genelife.Map;

namespace Genelife.UnitTests.Map;

/// <summary>
/// GLF-71: the pathfinder's queue order, measured as numbers.
///
/// <para>The old priority was <c>(F, G, X, Y)</c> with G ASCENDING, so among nodes on the goal's
/// F-plateau the shallowest was settled first. On open ground every node in the Manhattan rectangle
/// between start and target is on a plateau, so an N-tile route expanded ~N²/2 nodes: a 200-tile
/// open-ground diagonal returned <c>null</c> after 4,097 expansions against the production cap. The
/// order is now <c>(F, −G, X, Y)</c> — F still decides (so the path is still a shortest one), and
/// equal-F nodes are taken deepest-first, which walks at the goal: the same route now expands N+1.</para>
///
/// <para>These maps are synthetic and all-land on purpose: the cost being tested is the search order,
/// not the terrain, and an all-land map is the worst case for a plateau (a corridor forces the same
/// N+1 behaviour by construction). The counts are EXACT and are meant to be re-argued if the order
/// changes again — a looser assertion would not have caught the plateau.</para>
/// </summary>
public sealed class TilePathfinderTieBreakTests
{
    private static readonly int Cap = MovementOptions.Default.MaxPathLength;

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_200_tile_open_ground_route_routes_within_the_production_call()
    {
        var map = OpenMap(1024);

        var path = TilePathfinder.FindPath(map, new TileCoord(0, 0), new TileCoord(120, 80), Cap, out var iterations);

        Assert.NotNull(path);
        Assert.Equal(200, path!.Count);                        // Manhattan(120, 80) — still a shortest path
        Assert.Equal(201, iterations);                         // N + 1, not ~N²/2
        // Before the fix this same call returned null after 4,097 expansions.
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_long_straight_route_pins_its_expansion_count_as_a_number()
    {
        var map = OpenMap(2048);

        var path = TilePathfinder.FindPath(map, new TileCoord(-500, 0), new TileCoord(500, 0), Cap, out var iterations);

        Assert.NotNull(path);
        Assert.Equal(1_000, path!.Count);
        Assert.Equal(1_001, iterations);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_route_longer_than_the_old_plateau_ceiling_now_routes()
    {
        // 2,000 Manhattan tiles: the old order needed ~2M expansions and returned null at the cap.
        var map = OpenMap(2048);

        var path = TilePathfinder.FindPath(map, new TileCoord(-500, -500), new TileCoord(500, 500), Cap, out var iterations);

        Assert.NotNull(path);
        Assert.Equal(2_000, path!.Count);
        Assert.Equal(2_001, iterations);
        Assert.True(iterations <= Cap);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_walled_off_target_still_returns_null_and_stops()
    {
        // A full wall at x = 0 splits the map; the target beyond it can never be reached. The search
        // must exhaust the 2,048 walkable tiles it CAN reach and return null — the honest answer
        // GLF-69 turns into a refusal instead of a silently cleared target.
        var map = OpenMap(64, wallAtX: 0);

        var path = TilePathfinder.FindPath(map, new TileCoord(-10, 0), new TileCoord(10, 0), Cap, out var iterations);

        Assert.Null(path);
        Assert.Equal(2_048, iterations);                       // 32 columns x 64 rows on the start's side
        Assert.True(iterations <= Cap);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_short_budget_refuses_and_reports_the_one_extra_expansion()
    {
        var map = OpenMap(1024);

        var path = TilePathfinder.FindPath(map, new TileCoord(0, 0), new TileCoord(120, 80), 100, out var iterations);

        Assert.Null(path);                                     // 200 tiles do not fit a 100-tile call
        // The loop's guard runs AFTER incrementing, so a capped search reports maxLength + 1 dequeues.
        // Pinned as the measured number: it is the worst case a caller's per-tick budget pays for, and
        // PathfindingSystem subtracts exactly this. Reported in GLF-71, not changed here.
        Assert.Equal(101, iterations);
    }

    /// <summary>An all-land world of <paramref name="size"/> tiles, optionally split by a wall.</summary>
    private static WorldMap OpenMap(int size, int? wallAtX = null)
    {
        var options = new MapOptions { MapId = "pathfinder-test", Width = size, Height = size, Seed = 1 };
        var grid = TileGrid.Lazy(options.Bounds,
            tile => tile.X == wallAtX ? TileFlags.Water : TileFlags.Land);
        var generated = new GeneratedMap
        {
            Options = options,
            Tiles = grid,
            Lots = new List<MapLot>(),
            SpawnPoints = new List<TileCoord> { new(0, 0) },
            CanonicalSignature = "pathfinder-test",
        };
        var map = new WorldMap();
        map.Load(generated, options.Version);
        return map;
    }
}
