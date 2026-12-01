using System.Collections.Generic;

namespace Genelife.Map.Generation.Roads;

/// <summary>One enclosed non-road region of a mask — a candidate block, median, or an accidental hole.</summary>
public readonly record struct VoidRegion(int MinX, int MinY, int MaxX, int MaxY)
{
    public int Width => MaxX - MinX + 1;

    public int Height => MaxY - MinY + 1;

    public int Area => Width * Height;

    public bool Contains(int x, int y) => x >= MinX && x <= MaxX && y >= MinY && y <= MaxY;
}

/// <summary>
/// The validation harness of §9 — the study's five invariants (W1–W5) as measured functions over a
/// <see cref="RoadMask"/>. The study is explicit that this is built <b>before</b> the generator
/// because each invariant caught a real bug in its prototype (§2.2, §9).
///
/// <para>
/// W4 deserves its reputation: a T-junction whose stem is offset by one tile satisfies W1 (one
/// component), W2 (every tile in a 2×2), and W3 (no void) — and necks a 6 m street to one tile for
/// one row. A connectivity check is therefore <b>not</b> a substitute for the cut-plane scan.
/// </para>
/// </summary>
public static class RoadValidation
{
    private static readonly (int Dx, int Dy)[] Neighbours = [(1, 0), (-1, 0), (0, 1), (0, -1)];

    // ── W1 — single component (§2.2) ─────────────────────────────────────────

    /// <summary>
    /// Number of 4-connected road components. The one legal exception is a boulevard's carriageways
    /// along their length; they are joined at junction boxes and crossovers, so a correct network is
    /// still one component once those exists (§5). The test for a boulevard world is therefore "1",
    /// and the test for the deliberate W1 violation is "2".
    /// </summary>
    public static int ComponentCount(RoadMask mask)
    {
        var visited = new bool[mask.Bounds.Area];
        var components = 0;

        for (var y = mask.Bounds.MinY; y <= mask.Bounds.MaxY; y++)
        {
            for (var x = mask.Bounds.MinX; x <= mask.Bounds.MaxX; x++)
            {
                if (!mask.IsRoad(x, y) || visited[Index(mask, x, y)])
                    continue;

                components++;
                FloodFill(mask, visited, x, y);
            }
        }

        return components;
    }

    /// <summary>The size of every 4-connected road component, largest first.</summary>
    public static List<int> ComponentSizes(RoadMask mask)
    {
        var visited = new bool[mask.Bounds.Area];
        var sizes = new List<int>();

        for (var y = mask.Bounds.MinY; y <= mask.Bounds.MaxY; y++)
        {
            for (var x = mask.Bounds.MinX; x <= mask.Bounds.MaxX; x++)
            {
                if (!mask.IsRoad(x, y) || visited[Index(mask, x, y)])
                    continue;

                sizes.Add(FloodFill(mask, visited, x, y));
            }
        }

        sizes.Sort((a, b) => b.CompareTo(a));
        return sizes;
    }

    // ── W2 — no 1-tile passage (§2.2) ────────────────────────────────────────

    /// <summary>
    /// Road tiles that lie in no all-road 2×2 block. For a <c>w</c>-wide road this is the cheap
    /// version of "no 1-tile squeeze": a correctly rasterised band of width ≥ 2 has none, and a
    /// 1-tile-wide throat fails it.
    /// </summary>
    public static int TilesWithout2x2(RoadMask mask)
    {
        var bad = 0;
        for (var y = mask.Bounds.MinY; y <= mask.Bounds.MaxY; y++)
        {
            for (var x = mask.Bounds.MinX; x <= mask.Bounds.MaxX; x++)
            {
                if (mask.IsRoad(x, y) && !HasAllRoad2x2(mask, x, y))
                    bad++;
            }
        }

        return bad;
    }

    private static bool HasAllRoad2x2(RoadMask mask, int x, int y)
    {
        // Any of the four 2x2 blocks that contain this tile.
        if (BlockOk(mask, x, y) || BlockOk(mask, x - 1, y) || BlockOk(mask, x, y - 1) || BlockOk(mask, x - 1, y - 1))
            return true;
        return false;
    }

    private static bool BlockOk(RoadMask mask, int x, int y) =>
        mask.Bounds.Contains(new TileCoord(x, y)) &&
        mask.Bounds.Contains(new TileCoord(x + 1, y + 1)) &&
        mask.IsRoad(x, y) && mask.IsRoad(x + 1, y) && mask.IsRoad(x, y + 1) && mask.IsRoad(x + 1, y + 1);

    // ── W3 — no unintended enclosed void (§2.2) ──────────────────────────────

    /// <summary>
    /// Every non-road region that does not reach the mask border, as a bounding rectangle. City
    /// blocks and boulevard medians are legitimate; the count is compared against the expected block
    /// count, and a stray hole is a defect (§2.2).
    /// </summary>
    public static List<VoidRegion> EnclosedVoids(RoadMask mask)
    {
        var visited = new bool[mask.Bounds.Area];
        var voids = new List<VoidRegion>();

        for (var y = mask.Bounds.MinY; y <= mask.Bounds.MaxY; y++)
        {
            for (var x = mask.Bounds.MinX; x <= mask.Bounds.MaxX; x++)
            {
                if (mask.IsRoad(x, y) || visited[Index(mask, x, y)])
                    continue;

                voids.Add(FloodVoid(mask, visited, x, y, out var touchesBorder));
                if (touchesBorder)
                    voids.RemoveAt(voids.Count - 1);
            }
        }

        return voids;
    }

    /// <summary>
    /// Voids that are not reverse-covered by an intended enclosure (§2.2): a void whose rectangle
    /// is not inside any whitelisted rectangle (a block or a median) is stray, and a tiny void is a
    /// hole regardless of the whitelist. This is the check whose deliberate violation is a single
    /// punched hole in an otherwise-solid pavement.
    /// </summary>
    public static List<VoidRegion> StrayVoids(RoadMask mask, IReadOnlyList<VoidRegion> whitelist, int tinyArea = 4)
    {
        var stray = new List<VoidRegion>();
        foreach (var v in EnclosedVoids(mask))
        {
            if (v.Area <= tinyArea)
            {
                stray.Add(v);
                continue;
            }

            var covered = false;
            foreach (var w in whitelist)
            {
                if (w.MinX <= v.MinX && w.MinY <= v.MinY && w.MaxX >= v.MaxX && w.MaxY >= v.MaxY)
                {
                    covered = true;
                    break;
                }
            }

            if (!covered)
                stray.Add(v);
        }

        return stray;
    }

    // ── W4 — no cut plane of width 1 (§2.2) ──────────────────────────────────

    /// <summary>
    /// The throat detector. Scans every horizontal cut between rows <c>y</c>/<c>y+1</c> and every
    /// vertical cut between columns <c>x</c>/<c>x+1</c>; a cut with exactly one road tile crossing
    /// it is a 1-tile pinch. This is the only metric that catches a T-junction whose stem is offset
    /// by one tile — W1, W2 and W3 all pass that junction (§2.2, §4.3).
    /// </summary>
    public static int ThroatCuts(RoadMask mask)
    {
        var throats = 0;

        // Horizontal cuts: between rows y and y+1.
        for (var y = mask.Bounds.MinY; y < mask.Bounds.MaxY; y++)
        {
            var crossings = 0;
            for (var x = mask.Bounds.MinX; x <= mask.Bounds.MaxX; x++)
            {
                if (mask.IsRoad(x, y) && mask.IsRoad(x, y + 1))
                    crossings++;
            }

            if (crossings == 1)
                throats++;
        }

        // Vertical cuts: between columns x and x+1.
        for (var x = mask.Bounds.MinX; x < mask.Bounds.MaxX; x++)
        {
            var crossings = 0;
            for (var y = mask.Bounds.MinY; y <= mask.Bounds.MaxY; y++)
            {
                if (mask.IsRoad(x, y) && mask.IsRoad(x + 1, y))
                    crossings++;
            }

            if (crossings == 1)
                throats++;
        }

        return throats;
    }

    /// <summary>The cut positions of <see cref="ThroatCuts"/>, for a failing assertion that must name the pinch.</summary>
    public static List<(bool Horizontal, int At)> ThroatCutPositions(RoadMask mask)
    {
        var throats = new List<(bool, int)>();

        for (var y = mask.Bounds.MinY; y < mask.Bounds.MaxY; y++)
        {
            var crossings = 0;
            for (var x = mask.Bounds.MinX; x <= mask.Bounds.MaxX; x++)
            {
                if (mask.IsRoad(x, y) && mask.IsRoad(x, y + 1))
                    crossings++;
            }

            if (crossings == 1)
                throats.Add((true, y));
        }

        for (var x = mask.Bounds.MinX; x < mask.Bounds.MaxX; x++)
        {
            var crossings = 0;
            for (var y = mask.Bounds.MinY; y <= mask.Bounds.MaxY; y++)
            {
                if (mask.IsRoad(x, y) && mask.IsRoad(x + 1, y))
                    crossings++;
            }

            if (crossings == 1)
                throats.Add((false, x));
        }

        return throats;
    }

    // ── W5 — junction rectangularity (§2.2) ──────────────────────────────────

    /// <summary>
    /// Junction boxes whose footprint is not a solid <c>wA × wB</c> rectangle — an L-shaped or
    /// notched junction (a staggered-stem trap, §4.3). A correct box is fully road; the deliberate
    /// violation is a stem offset by one tile so part of the box is bare.
    /// </summary>
    public static List<JunctionBox> NonRectangularJunctions(RoadMask mask, IReadOnlyList<JunctionBox> junctions)
    {
        var bad = new List<JunctionBox>();
        foreach (var box in junctions)
        {
            var solid = true;
            for (var y = box.MinY; y <= box.MaxY && solid; y++)
            {
                for (var x = box.MinX; x <= box.MaxX; x++)
                {
                    if (!mask.Bounds.Contains(new TileCoord(x, y)) || !mask.IsRoad(x, y))
                    {
                        solid = false;
                        break;
                    }
                }
            }

            if (!solid)
                bad.Add(box);
        }

        return bad;
    }

    /// <summary>
    /// Width monotonicity of §9 test 4: every junction box is exactly <c>width(classA) ×
    /// width(classB)</c>. Catches an off-by-one in the width table rather than in the geometry.
    /// </summary>
    public static bool JunctionWidthsConsistent(IReadOnlyList<JunctionBox> junctions)
    {
        foreach (var box in junctions)
        {
            if (box.Width != RoadWidths.Of(box.VerticalClass) || box.Height != RoadWidths.Of(box.HorizontalClass))
                return false;
        }

        return true;
    }

    // ── shared helpers ───────────────────────────────────────────────────────

    private static int FloodFill(RoadMask mask, bool[] visited, int startX, int startY)
    {
        var stack = new Stack<(int X, int Y)>();
        stack.Push((startX, startY));
        visited[Index(mask, startX, startY)] = true;
        var size = 0;

        while (stack.Count > 0)
        {
            var (x, y) = stack.Pop();
            size++;
            foreach (var (dx, dy) in Neighbours)
            {
                var nx = x + dx;
                var ny = y + dy;
                if (nx < mask.Bounds.MinX || nx > mask.Bounds.MaxX || ny < mask.Bounds.MinY || ny > mask.Bounds.MaxY)
                    continue;
                if (visited[Index(mask, nx, ny)] || !mask.IsRoad(nx, ny))
                    continue;

                visited[Index(mask, nx, ny)] = true;
                stack.Push((nx, ny));
            }
        }

        return size;
    }

    private static VoidRegion FloodVoid(RoadMask mask, bool[] visited, int startX, int startY, out bool touchesBorder)
    {
        var stack = new Stack<(int X, int Y)>();
        stack.Push((startX, startY));
        visited[Index(mask, startX, startY)] = true;
        touchesBorder = false;

        var minX = startX;
        var maxX = startX;
        var minY = startY;
        var maxY = startY;

        while (stack.Count > 0)
        {
            var (x, y) = stack.Pop();
            minX = Math.Min(minX, x);
            maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y);
            maxY = Math.Max(maxY, y);

            if (x == mask.Bounds.MinX || x == mask.Bounds.MaxX || y == mask.Bounds.MinY || y == mask.Bounds.MaxY)
                touchesBorder = true;

            foreach (var (dx, dy) in Neighbours)
            {
                var nx = x + dx;
                var ny = y + dy;
                if (nx < mask.Bounds.MinX || nx > mask.Bounds.MaxX || ny < mask.Bounds.MinY || ny > mask.Bounds.MaxY)
                    continue;
                if (visited[Index(mask, nx, ny)] || mask.IsRoad(nx, ny))
                    continue;

                visited[Index(mask, nx, ny)] = true;
                stack.Push((nx, ny));
            }
        }

        return new VoidRegion(minX, minY, maxX, maxY);
    }

    private static int Index(RoadMask mask, int x, int y) =>
        (y - mask.Bounds.MinY) * mask.Bounds.Width + (x - mask.Bounds.MinX);
}
