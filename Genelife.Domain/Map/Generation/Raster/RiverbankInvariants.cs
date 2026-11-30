namespace Genelife.Map.Generation.Raster;

/// <summary>One failed invariant, with the measurement that failed.</summary>
public sealed record InvariantViolation(string Invariant, string Detail);

/// <summary>The result of checking the four riverbank invariants.</summary>
public sealed class InvariantReport
{
    public InvariantReport(IReadOnlyList<InvariantViolation> violations, int riverCount, int waterComponents)
    {
        Violations = violations;
        RiverCount = riverCount;
        WaterComponents = waterComponents;
    }

    public IReadOnlyList<InvariantViolation> Violations { get; }

    public bool Ok => Violations.Count == 0;

    public int RiverCount { get; }

    public int WaterComponents { get; }

    public string Describe()
    {
        if (Ok)
            return $"all four invariants hold ({RiverCount} rivers, {WaterComponents} water components)";

        return string.Join("; ", Violations.Select(v => $"{v.Invariant}: {v.Detail}"));
    }
}

/// <summary>
/// The four invariants the riverbank smoothing must not break, from
/// <c>docs/research/world-generation/README.md</c> §10.2:
/// <list type="number">
/// <item><description>river continuity — each river's water stays one 4-connected component;</description></item>
/// <item><description>minimum width — no river section narrows below 3 tiles;</description></item>
/// <item><description>no orphan water — no water component smaller than the orphan floor;</description></item>
/// <item><description>small features exempt — ponds narrower than the exempt size are untouched.</description></item>
/// </list>
/// Each check returns a violation list; an empty list means the invariant holds.
/// </summary>
public static class RiverbankInvariants
{
    public const int MinimumRiverWidth = 3;
    public const int OrphanAreaTiles = 4;
    public const int SmallFeatureAreaTiles = 25;

    /// <summary>Invariant 1: every river's wet tiles are one 4-connected component.</summary>
    public static IReadOnlyList<InvariantViolation> CheckContinuity(RasterMask mask)
    {
        var violations = new List<InvariantViolation>();
        var visited = new bool[mask.Water.Length];
        var byRiver = new Dictionary<int, List<int>>();

        for (var i = 0; i < mask.Water.Length; i++)
        {
            if (mask.Water[i] != (byte)RasterWater.River)
                continue;
            var id = mask.RiverId[i];
            if (id <= 0)
                continue;
            if (!byRiver.TryGetValue(id, out var list))
                byRiver[id] = list = new List<int>();
            list.Add(i);
        }

        foreach (var (riverId, tiles) in byRiver.OrderBy(pair => pair.Key))
        {
            var components = 0;
            foreach (var start in tiles)
            {
                if (visited[start])
                    continue;

                components++;
                var stack = new Stack<int>();
                stack.Push(start);
                visited[start] = true;

                while (stack.Count > 0)
                {
                    var current = stack.Pop();
                    var x = mask.Bounds.MinX + current % mask.Bounds.Width;
                    var y = mask.Bounds.MinY + current / mask.Bounds.Width;

                    Visit(x - 1, y);
                    Visit(x + 1, y);
                    Visit(x, y - 1);
                    Visit(x, y + 1);
                }

                void Visit(int x, int y)
                {
                    if (!mask.Contains(x, y))
                        return;
                    var index = mask.Index(x, y);
                    if (visited[index] || mask.Water[index] != (byte)RasterWater.River)
                        return;
                    if (mask.RiverId[index] != riverId)
                        return;
                    visited[index] = true;
                    stack.Push(index);
                }
            }

            if (components > 1)
            {
                violations.Add(new InvariantViolation(
                    "continuity",
                    $"river {riverId} is split into {components} 4-connected components"));
            }
        }

        return violations;
    }

    /// <summary>
    /// Invariant 2: no river section narrows below <paramref name="minimumWidth"/>
    /// tiles. The width is measured perpendicular to the centreline at every
    /// polyline point, so a smoothed section that thinned is caught even when it
    /// stayed connected.
    /// </summary>
    public static IReadOnlyList<InvariantViolation> CheckMinimumWidth(
        RasterMask mask,
        IReadOnlyList<RiverPolyline> rivers,
        int minimumWidth = MinimumRiverWidth)
    {
        var violations = new List<InvariantViolation>();

        foreach (var river in rivers)
        {
            var points = river.Points;
            for (var i = 0; i < points.Count; i++)
            {
                var previous = points[Math.Max(0, i - 1)];
                var next = points[Math.Min(points.Count - 1, i + 1)];
                var tx = next.X - previous.X;
                var ty = next.Y - previous.Y;
                var length = Math.Sqrt(tx * tx + ty * ty);
                if (length <= double.Epsilon)
                    continue;

                var nx = -ty / length;
                var ny = tx / length;
                var width = MeasurePerpendicularWidth(mask, points[i].X, points[i].Y, nx, ny, minimumWidth * 2);
                if (width < minimumWidth)
                {
                    violations.Add(new InvariantViolation(
                        "minimum-width",
                        $"river {river.RiverId} at ({points[i].X:0.#},{points[i].Y:0.#}) is {width:0.#} tiles wide (minimum {minimumWidth})"));
                }
            }
        }

        return violations;
    }

    /// <summary>Invariant 3: no water component is smaller than the orphan floor.</summary>
    public static IReadOnlyList<InvariantViolation> CheckNoOrphanWater(
        RasterMask mask,
        int orphanArea = OrphanAreaTiles)
    {
        var violations = new List<InvariantViolation>();
        var visited = new bool[mask.Water.Length];

        for (var i = 0; i < mask.Water.Length; i++)
        {
            if (visited[i] || mask.Water[i] == (byte)RasterWater.Dry)
                continue;

            var area = 0;
            var stack = new Stack<int>();
            stack.Push(i);
            visited[i] = true;

            while (stack.Count > 0)
            {
                var current = stack.Pop();
                area++;
                var x = mask.Bounds.MinX + current % mask.Bounds.Width;
                var y = mask.Bounds.MinY + current / mask.Bounds.Width;

                Visit(x - 1, y);
                Visit(x + 1, y);
                Visit(x, y - 1);
                Visit(x, y + 1);
            }

            if (area < orphanArea)
            {
                var x = mask.Bounds.MinX + i % mask.Bounds.Width;
                var y = mask.Bounds.MinY + i / mask.Bounds.Width;
                violations.Add(new InvariantViolation(
                    "no-orphan-water",
                    $"water component of {area} tiles at ({x},{y}) is below the {orphanArea}-tile floor"));
            }

            void Visit(int x, int y)
            {
                if (!mask.Contains(x, y))
                    return;
                var index = mask.Index(x, y);
                if (visited[index] || mask.Water[index] == (byte)RasterWater.Dry)
                    return;
                visited[index] = true;
                stack.Push(index);
            }
        }

        return violations;
    }

    /// <summary>
    /// Invariant 4: components smaller than <paramref name="smallArea"/> are
    /// exempt from smoothing and must be byte-for-byte unchanged.
    /// </summary>
    public static IReadOnlyList<InvariantViolation> CheckSmallFeaturesExempt(
        RasterMask before,
        RasterMask after,
        int smallArea = SmallFeatureAreaTiles)
    {
        var violations = new List<InvariantViolation>();
        var visited = new bool[before.Water.Length];

        for (var i = 0; i < before.Water.Length; i++)
        {
            if (visited[i] || before.Water[i] == (byte)RasterWater.Dry)
                continue;

            var component = new List<int>();
            var stack = new Stack<int>();
            stack.Push(i);
            visited[i] = true;

            while (stack.Count > 0)
            {
                var current = stack.Pop();
                component.Add(current);
                var x = before.Bounds.MinX + current % before.Bounds.Width;
                var y = before.Bounds.MinY + current / before.Bounds.Width;

                Visit(x - 1, y);
                Visit(x + 1, y);
                Visit(x, y - 1);
                Visit(x, y + 1);
            }

            if (component.Count >= smallArea)
                continue;

            foreach (var index in component)
            {
                if (after.Water[index] != before.Water[index] || after.RiverId[index] != before.RiverId[index])
                {
                    var x = before.Bounds.MinX + index % before.Bounds.Width;
                    var y = before.Bounds.MinY + index / before.Bounds.Width;
                    violations.Add(new InvariantViolation(
                        "small-features-exempt",
                        $"small component ({component.Count} tiles) changed at ({x},{y})"));
                    break;
                }
            }

            void Visit(int x, int y)
            {
                if (!before.Contains(x, y))
                    return;
                var index = before.Index(x, y);
                if (visited[index] || before.Water[index] == (byte)RasterWater.Dry)
                    return;
                visited[index] = true;
                stack.Push(index);
            }
        }

        return violations;
    }

    /// <summary>Runs all four checks over one raster world.</summary>
    public static InvariantReport Check(RasterWorld world, IReadOnlyList<RiverPolyline> rivers)
    {
        var smoothed = ToMask(world, smoothed: true);
        var raw = ToMask(world, smoothed: false);

        var violations = new List<InvariantViolation>();
        violations.AddRange(CheckContinuity(smoothed));
        violations.AddRange(CheckMinimumWidth(smoothed, rivers));
        violations.AddRange(CheckNoOrphanWater(smoothed));
        violations.AddRange(CheckSmallFeaturesExempt(raw, smoothed));

        return new InvariantReport(violations, rivers.Count, CountComponents(smoothed));
    }

    /// <summary>
    /// A cheap staircase metric: the number of 2×2 blocks with exactly one or
    /// exactly three water tiles. A staircase bank produces many; a smoothed bank
    /// produces few. Lower is smoother.
    /// </summary>
    public static int StaircaseMetric(RasterMask mask)
    {
        var count = 0;
        for (var y = mask.Bounds.MinY; y < mask.Bounds.MaxY; y++)
        {
            for (var x = mask.Bounds.MinX; x < mask.Bounds.MaxX; x++)
            {
                var wet = 0;
                if (mask.IsWater(x, y)) wet++;
                if (mask.IsWater(x + 1, y)) wet++;
                if (mask.IsWater(x, y + 1)) wet++;
                if (mask.IsWater(x + 1, y + 1)) wet++;
                if (wet == 1 || wet == 3)
                    count++;
            }
        }

        return count;
    }

    /// <summary>
    /// The water/ground boundary length in 4-connected edges. A staircase bank
    /// has a longer perimeter than a smooth bank enclosing the same area, so a
    /// lower perimeter at the same area is the measurable "less staircase" signal.
    /// </summary>
    public static int BoundaryPerimeter(RasterMask mask)
    {
        var count = 0;
        for (var y = mask.Bounds.MinY; y <= mask.Bounds.MaxY; y++)
        {
            for (var x = mask.Bounds.MinX; x <= mask.Bounds.MaxX; x++)
            {
                if (!mask.IsWater(x, y))
                    continue;
                if (!mask.IsWater(x - 1, y)) count++;
                if (!mask.IsWater(x + 1, y)) count++;
                if (!mask.IsWater(x, y - 1)) count++;
                if (!mask.IsWater(x, y + 1)) count++;
            }
        }

        return count;
    }

    public static RasterMask ToMask(RasterWorld world, bool smoothed)
    {
        var mask = new RasterMask(world.Bounds);
        var water = smoothed ? world.Water : world.RawWater;
        var riverId = smoothed ? world.RiverId : world.RawRiverId;
        Array.Copy(water, mask.Water, water.Length);
        Array.Copy(riverId, mask.RiverId, riverId.Length);
        return mask;
    }

    private static double MeasurePerpendicularWidth(
        RasterMask mask,
        double px,
        double py,
        double nx,
        double ny,
        double limit)
    {
        var start = FindWater(mask, px, py);
        if (start is null)
            return 0;

        var negative = 0.0;
        var positive = 0.0;
        while (negative < limit)
        {
            negative += 0.5;
            if (!IsWaterNear(mask, px - nx * negative, py - ny * negative))
                break;
        }

        while (positive < limit)
        {
            positive += 0.5;
            if (!IsWaterNear(mask, px + nx * positive, py + ny * positive))
                break;
        }

        return negative + positive;
    }

    private static (int X, int Y)? FindWater(RasterMask mask, double px, double py)
    {
        var x = (int)Math.Floor(px);
        var y = (int)Math.Floor(py);
        for (var radius = 0; radius <= 2; radius++)
        {
            for (var dy = -radius; dy <= radius; dy++)
            {
                for (var dx = -radius; dx <= radius; dx++)
                {
                    if (mask.IsWater(x + dx, y + dy))
                        return (x + dx, y + dy);
                }
            }
        }

        return null;
    }

    private static bool IsWaterNear(RasterMask mask, double px, double py)
    {
        var x = (int)Math.Floor(px);
        var y = (int)Math.Floor(py);
        return mask.IsWater(x, y);
    }

    private static int CountComponents(RasterMask mask)
    {
        var visited = new bool[mask.Water.Length];
        var count = 0;
        for (var i = 0; i < mask.Water.Length; i++)
        {
            if (visited[i] || mask.Water[i] == (byte)RasterWater.Dry)
                continue;
            count++;
            var stack = new Stack<int>();
            stack.Push(i);
            visited[i] = true;
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                var x = mask.Bounds.MinX + current % mask.Bounds.Width;
                var y = mask.Bounds.MinY + current / mask.Bounds.Width;
                Visit(x - 1, y);
                Visit(x + 1, y);
                Visit(x, y - 1);
                Visit(x, y + 1);
            }

            void Visit(int x, int y)
            {
                if (!mask.Contains(x, y))
                    return;
                var index = mask.Index(x, y);
                if (visited[index] || mask.Water[index] == (byte)RasterWater.Dry)
                    return;
                visited[index] = true;
                stack.Push(index);
            }
        }

        return count;
    }
}
