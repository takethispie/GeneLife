namespace Genelife.Map;

public static class TilePathfinder
{
    private static readonly (int X, int Y)[] Directions =
    {
        (0, -1),
        (0, 1),
        (-1, 0),
        (1, 0)
    };

    public static List<TileCoord>? FindPath(
        WorldMap map,
        TileCoord start,
        TileCoord target,
        int maxLength = 4096) =>
        FindPath(map, start, target, maxLength, out _);

    /// <summary>
    /// Finds a path and reports how many nodes were expanded, so callers can
    /// enforce a per-tick work budget based on actual cost rather than the
    /// worst-case limit.
    /// <para>
    /// <paramref name="maxLength"/> is a hard cap on <b>both</b> the path's tile
    /// length (the g-score bound) and the number of nodes expanded. The second
    /// half is what makes the reported <paramref name="iterations"/> a real work
    /// budget: bounding only the g-score let an <b>unreachable</b> target expand
    /// every tile within a Manhattan cost of <paramref name="maxLength"/> —
    /// <c>O(maxLength²)</c> nodes. At the 32000 extent the live path budget of
    /// 8192 then meant ~1e8 node expansions and ~20 GB allocated in a single
    /// tick, while the caller's budget read 8192 and no per-system timer showed
    /// it (the tick-path systems run unbudgeted on non-sampled ticks).
    /// </para>
    /// <para>
    /// <b>Measured cost, so nobody reaches for the cap blind (2026-12-05, all-land 16,000², this call):</b>
    /// ~<b>3.3 µs per expansion</b>; a 400-tile route 0.9 ms / 401 expansions, a 4,000-tile route 13.4 ms /
    /// 4,001. A <b>failed</b> request costs the cap — <b>≈12 ms</b> / 4,097 expansions at 4,096 (≈22 ms at
    /// 8,192) — and one impossible request at 4,096 therefore eats <b>~25 %</b> of a tick's pathfinding
    /// budget (<see cref="MovementOptions.MaxPathIterationsPerTick"/> = 16,384 against a 50 ms tick). The cap
    /// is a <b>guard</b>, not a design number: the design number is the walk budget a session can afford
    /// (<c>PlayerOnboarding.WalkBudgetTiles</c>). Raising this constant buys routes the player will not walk
    /// and doubles the tick's worst case — change the geometry instead.
    /// </para>
    /// </summary>
    public static List<TileCoord>? FindPath(
        WorldMap map,
        TileCoord start,
        TileCoord target,
        int maxLength,
        out int iterations)
    {
        iterations = 0;

        if (!map.IsWalkable(start) || !map.IsWalkable(target))
            return null;
        if (start == target)
            return new List<TileCoord>();

        // Priority: lowest F first (the A* order), then DEEPEST G first, then X and Y for determinism.
        //
        // The G term is the whole cost of the search on open ground. With G ascending (the old order)
        // every node on the goal's F-plateau is settled before the goal is reached, so an N-tile route
        // across open tiles expands the whole Manhattan rectangle between start and target — ~N^2/2
        // nodes. At the documented cap of 4,096 that made a ~90-tile open route unroutable. On a
        // 4-direction grid with a Manhattan heuristic every plateau node is on a shortest path, so
        // preferring the deepest one walks straight at the goal and the expansions fall to ~N. F still
        // decides first, so the path returned is still a shortest one: no node with a larger F is ever
        // expanded before the goal.
        var open = new PriorityQueue<TileCoord, (int F, int NegG, int X, int Y)>();
        var cameFrom = new Dictionary<TileCoord, TileCoord>();
        var gScore = new Dictionary<TileCoord, int> { [start] = 0 };
        open.Enqueue(start, (Heuristic(start, target), 0, start.X, start.Y));

        while (open.TryDequeue(out var current, out _))
        {
            if (++iterations > maxLength)
                return null;

            if (current == target)
                return Reconstruct(cameFrom, start, target);

            var currentG = gScore[current];
            if (currentG >= maxLength)
                continue;

            foreach (var (dx, dy) in Directions)
            {
                var next = new TileCoord(current.X + dx, current.Y + dy);
                if (!map.IsWalkable(next))
                    continue;

                var tentative = currentG + 1;
                if (gScore.TryGetValue(next, out var known) && tentative >= known)
                    continue;

                gScore[next] = tentative;
                cameFrom[next] = current;
                var f = tentative + Heuristic(next, target);
                open.Enqueue(next, (f, -tentative, next.X, next.Y));
            }
        }

        return null;
    }

    private static int Heuristic(TileCoord from, TileCoord to) => from.ManhattanDistanceTo(to);

    private static List<TileCoord> Reconstruct(
        Dictionary<TileCoord, TileCoord> cameFrom,
        TileCoord start,
        TileCoord target)
    {
        var path = new List<TileCoord>();
        var current = target;
        while (current != start)
        {
            path.Add(current);
            if (!cameFrom.TryGetValue(current, out current))
                return new List<TileCoord>();
        }

        path.Reverse();
        return path;
    }
}
