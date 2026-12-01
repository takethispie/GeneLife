using Genelife.Map.Generation.Settlement;
using SettlementRecord = Genelife.Map.Generation.Settlement.Settlement;

namespace Genelife.Map.Generation.Zoning;

/// <summary>
/// The measured §14 "ring test" for a <see cref="LandUseModel"/>. Every field is one row of the
/// validation table in
/// <c>docs/research/world-generation/02-settlements-and-zoning/README.md</c> §14, measured rather than
/// asserted, so "the rings are gone" is a gate and not a claim.
/// </summary>
public sealed record ZoneReport
{
    public required int Blocks { get; init; }
    public required double NatureFraction { get; init; }
    public required IReadOnlyDictionary<string, double> ZoneShares { get; init; }

    // §14.1 radial entropy — H(r)/log|C|, mean > 0.45, ≤ 8 of 24 radii below 0.30.
    public required int SettlementsMeasured { get; init; }
    public required double MeanRadialEntropy { get; init; }
    public required int WorstLowEntropyRadii { get; init; }
    public required int FailingSettlements { get; init; }

    // §14.2 anisotropy — ≥ 40 % of tracked-class area in districts with axis ratio > 1.6.
    public required double AnisotropicAreaFraction { get; init; }
    public required int TrackedDistricts { get; init; }

    // §14.3 multiple occupancy — each class in ≥ 2 disjoint districts in a City-rank settlement.
    public required int CityDistricts { get; init; }
    public required int ClassesWithTwoOrMoreDistricts { get; init; }
    public required IReadOnlyDictionary<string, int> CityClassDistricts { get; init; }

    // §14.4 urban-mask boundary fractal dimension — target 1.2–1.5.
    public required double BoundaryFractalDimension { get; init; }
    public required int[] BoundaryBoxCounts { get; init; }

    // §14.5 coincident boundaries — no class pair above Jaccard 0.6.
    public required double MaxCoincidentBoundaryJaccard { get; init; }
    public required string MaxCoincidentPair { get; init; }
    public required int PairsOverThreshold { get; init; }
}

/// <summary>Measures the §14 ring test from a land-use model.</summary>
public static class ZoneValidation
{
    private const int Radii = 24;
    private const int Angles = 128;
    private const double LowEntropyThreshold = 0.30;
    private const double JaccardThreshold = 0.6;

    public static ZoneReport Measure(LandUseModel model)
    {
        var counts = new int[Zones.All.Length];
        foreach (var zone in model.Blocks)
            counts[(int)zone]++;

        var total = model.Blocks.Length;
        var shares = new Dictionary<string, double>();
        foreach (var zone in Zones.All)
            shares[Zones.Name(zone)] = total == 0 ? 0 : (double)counts[(int)zone] / total;

        var (meanEntropy, worstLow, failing, measured) = RadialEntropy(model);
        var (anisotropicFraction, trackedDistricts) = Anisotropy(model);
        var (cityDistricts, twoPlus, cityByClass) = MultipleOccupancy(model);
        var (fractal, boxCounts) = BoundaryFractalDimension(model);
        var (maxJaccard, pair, over) = CoincidentBoundaries(model);

        return new ZoneReport
        {
            Blocks = total,
            NatureFraction = shares[Zones.Name(Zone.Nature)],
            ZoneShares = shares,
            SettlementsMeasured = measured,
            MeanRadialEntropy = meanEntropy,
            WorstLowEntropyRadii = worstLow,
            FailingSettlements = failing,
            AnisotropicAreaFraction = anisotropicFraction,
            TrackedDistricts = trackedDistricts,
            CityDistricts = cityDistricts,
            ClassesWithTwoOrMoreDistricts = twoPlus,
            CityClassDistricts = cityByClass,
            BoundaryFractalDimension = fractal,
            BoundaryBoxCounts = boxCounts,
            MaxCoincidentBoundaryJaccard = maxJaccard,
            MaxCoincidentPair = pair,
            PairsOverThreshold = over
        };
    }

    // ── §14.1 radial entropy ─────────────────────────────────────────────────

    private static (double Mean, int WorstLow, int Failing, int Measured) RadialEntropy(LandUseModel model)
    {
        var settlements = model.Siting.Settlements;
        var world = model.Siting.Terrain.Grid.World;

        double entropySum = 0;
        var samples = 0;
        var worstLow = 0;
        var failing = 0;
        var measured = 0;

        foreach (var s in settlements)
        {
            // Only settlements wide enough for 24 distinct radii to land on different blocks carry the
            // "looks like a ring" complaint; a one-block hamlet is trivially uniform.
            if (s.Rank < Rank.Town || s.Radius < model.Options.BlockTiles)
                continue;

            measured++;

            // |C| — the distinct classes actually present in the footprint, the honest normaliser.
            var classSet = new HashSet<Zone>();
            for (var r = model.Options.BlockTiles; r <= s.Radius; r += model.Options.BlockTiles)
            for (var a = 0; a < Angles; a += 8)
            {
                var (x, y) = Polar(s, r, a);
                if (world.Contains(new TileCoord(x, y)))
                    classSet.Add(model.ClassifyAt(x, y));
            }

            var logC = classSet.Count > 1 ? Math.Log(classSet.Count) : 0;
            var low = 0;

            for (var i = 0; i < Radii; i++)
            {
                var radius = s.Radius * (i + 1) / Radii;
                var tally = new Dictionary<Zone, int>();
                var n = 0;

                for (var a = 0; a < Angles; a++)
                {
                    var (x, y) = Polar(s, radius, a);
                    if (!world.Contains(new TileCoord(x, y)))
                        continue;

                    var zone = model.ClassifyAt(x, y);
                    tally[zone] = tally.GetValueOrDefault(zone) + 1;
                    n++;
                }

                if (n == 0 || logC <= 0)
                    continue;

                var entropy = 0.0;
                foreach (var count in tally.Values)
                {
                    var p = (double)count / n;
                    entropy -= p * Math.Log(p);
                }

                var normalised = entropy / logC;
                entropySum += normalised;
                samples++;
                if (normalised < LowEntropyThreshold)
                    low++;
            }

            worstLow = Math.Max(worstLow, low);
            if (low > 8)
                failing++;
        }

        return (samples == 0 ? 0 : entropySum / samples, worstLow, failing, measured);
    }

    private static (int X, int Y) Polar(SettlementRecord s, double radius, int angleIndex)
    {
        var angle = Math.Tau * angleIndex / Angles;
        return ((int)Math.Round(s.X + Math.Cos(angle) * radius), (int)Math.Round(s.Y + Math.Sin(angle) * radius));
    }

    // ── §14.2 anisotropy ─────────────────────────────────────────────────────

    private static (double Fraction, int Districts) Anisotropy(LandUseModel model)
    {
        double trackedArea = 0;
        double anisotropicArea = 0;
        var districts = 0;

        foreach (var zone in Zones.All)
        {
            if (!Zones.IsAnisotropyTracked(zone))
                continue;

            var (labels, count) = LabelComponents(model, zone, 0, model.BlocksX - 1, 0, model.BlocksY - 1);
            for (var label = 1; label <= count; label++)
            {
                var cells = new List<int>();
                for (var i = 0; i < labels.Length; i++)
                {
                    if (labels[i] == label)
                        cells.Add(i);
                }

                if (cells.Count < 3)
                    continue;

                districts++;
                trackedArea += cells.Count;

                var ratio = AxisRatio(model, cells);
                if (ratio > 1.6)
                    anisotropicArea += cells.Count;
            }
        }

        return (trackedArea == 0 ? 0 : anisotropicArea / trackedArea, districts);
    }

    private static double AxisRatio(LandUseModel model, List<int> cells)
    {
        double mx = 0, my = 0;
        foreach (var index in cells)
        {
            mx += model.BlockXOf(index);
            my += model.BlockYOf(index);
        }

        mx /= cells.Count;
        my /= cells.Count;

        double sxx = 0, syy = 0, sxy = 0;
        foreach (var index in cells)
        {
            var dx = model.BlockXOf(index) - mx;
            var dy = model.BlockYOf(index) - my;
            sxx += dx * dx;
            syy += dy * dy;
            sxy += dx * dy;
        }

        sxx /= cells.Count;
        syy /= cells.Count;
        sxy /= cells.Count;

        var trace = sxx + syy;
        var diff = Math.Sqrt((sxx - syy) * (sxx - syy) + 4 * sxy * sxy);
        var l1 = (trace + diff) / 2;
        var l2 = (trace - diff) / 2;
        return l2 <= 1e-9 ? double.PositiveInfinity : Math.Sqrt(l1 / l2);
    }

    // ── §14.3 multiple occupancy ─────────────────────────────────────────────

    private static (int Districts, int TwoPlus, IReadOnlyDictionary<string, int> ByClass) MultipleOccupancy(LandUseModel model)
    {
        SettlementRecord? city = null;
        foreach (var s in model.Siting.Settlements)
        {
            if (city is null || s.Rank > city.Rank || (s.Rank == city.Rank && s.Radius > city.Radius))
                city = s;
        }

        var byClass = new Dictionary<string, int>();
        if (city is null)
            return (0, 0, byClass);

        var box = (int)(city.Radius * 1.2);
        var bt = model.Options.BlockTiles;
        var bx0 = Math.Max(0, FloorDiv(city.X - box, bt) - model.MinBlockX);
        var bx1 = Math.Min(model.BlocksX - 1, FloorDiv(city.X + box, bt) - model.MinBlockX);
        var by0 = Math.Max(0, FloorDiv(city.Y - box, bt) - model.MinBlockY);
        var by1 = Math.Min(model.BlocksY - 1, FloorDiv(city.Y + box, bt) - model.MinBlockY);

        var districts = 0;
        var twoPlus = 0;

        foreach (var zone in Zones.All)
        {
            if (!Zones.IsUrban(zone))
                continue;

            var (labels, count) = LabelComponents(model, zone, bx0, bx1, by0, by1);
            if (count == 0)
                continue;

            byClass[Zones.Name(zone)] = count;
            districts += count;
            if (count >= 2)
                twoPlus++;
        }

        return (districts, twoPlus, byClass);
    }

    // ── §14.4 boundary fractal dimension ─────────────────────────────────────

    private static (double Dimension, int[] BoxCounts) BoundaryFractalDimension(LandUseModel model)
    {
        SettlementRecord? focus = null;
        foreach (var s in model.Siting.Settlements)
        {
            if (focus is null || s.Radius > focus.Radius)
                focus = s;
        }

        if (focus is null)
            return (0, []);

        var world = model.Siting.Terrain.Grid.World;

        // The shipped map is quantised to the provisional 96-tile block lattice (§8.1), so it has no
        // boundary detail below 96 tiles and §14's 4/8/16/32-tile boxes would be degenerate on it. §14's
        // target is a property of the urban MASK, so box-count the continuous field mask at tile
        // resolution — the same mask the blocks are the quantisation of.
        const int step = 1;
        var half = (int)Math.Min(1600, focus.Radius * 3 / 2);
        var minX = Math.Max(world.MinX, focus.X - half);
        var maxX = Math.Min(world.MaxX, focus.X + half);
        var minY = Math.Max(world.MinY, focus.Y - half);
        var maxY = Math.Min(world.MaxY, focus.Y + half);
        var gridW = (maxX - minX) / step + 1;
        var gridH = (maxY - minY) / step + 1;

        var urban = new bool[gridW * gridH];
        for (var gy = 0; gy < gridH; gy++)
        for (var gx = 0; gx < gridW; gx++)
            urban[gy * gridW + gx] = model.IsUrbanAt(minX + gx * step, minY + gy * step);

        int[] boxCells = [4, 8, 16, 32];
        int[] tileSizes = [4, 8, 16, 32];
        var logN = new double[boxCells.Length];
        var logInvS = new double[boxCells.Length];
        var boxCounts = new int[boxCells.Length];

        for (var k = 0; k < boxCells.Length; k++)
        {
            var s = boxCells[k];
            var boxes = 0;
            for (var by = 0; by + s <= gridH; by += s)
            {
                for (var bx = 0; bx + s <= gridW; bx += s)
                {
                    var anyUrban = false;
                    var anyOther = false;
                    for (var y = 0; y < s && !(anyUrban && anyOther); y++)
                    for (var x = 0; x < s; x++)
                    {
                        if (urban[(by + y) * gridW + bx + x]) anyUrban = true;
                        else anyOther = true;
                    }

                    if (anyUrban && anyOther)
                        boxes++;
                }
            }

            logN[k] = Math.Log(Math.Max(1, boxes));
            logInvS[k] = Math.Log(1.0 / tileSizes[k]);
            boxCounts[k] = boxes;
        }

        // Least-squares slope of log N against log(1/s) → fractal dimension.
        double sx = 0, sy = 0, sxx = 0, sxy = 0;
        for (var k = 0; k < boxCells.Length; k++)
        {
            sx += logInvS[k];
            sy += logN[k];
            sxx += logInvS[k] * logInvS[k];
            sxy += logInvS[k] * logN[k];
        }

        var n = boxCells.Length;
        var denom = n * sxx - sx * sx;
        // N(s) ∝ s^-D, so log N = D · log(1/s): the slope against log(1/s) IS the dimension.
        return (Math.Abs(denom) < 1e-12 ? 0 : (n * sxy - sx * sy) / denom, boxCounts);
    }

    // ── §14.5 coincident boundaries ──────────────────────────────────────────

    private static (double Max, string Pair, int Over) CoincidentBoundaries(LandUseModel model)
    {
        var bx = model.BlocksX;
        var by = model.BlocksY;

        // A boundary segment is a shared EDGE between two differently-classed blocks, and it belongs to
        // BOTH classes' boundary sets. Two classes sharing a pipeline of boundaries (Jaccard > 0.6) would
        // mean a shared noise field (§2) — the bug this row exists to catch.
        var boundary = new HashSet<long>[Zones.All.Length];
        for (var i = 0; i < boundary.Length; i++)
            boundary[i] = new HashSet<long>();

        for (var y = 0; y < by; y++)
        {
            for (var x = 0; x < bx; x++)
            {
                var index = y * bx + x;
                var zone = (int)model.Blocks[index];

                if (x < bx - 1)
                {
                    var other = (int)model.Blocks[index + 1];
                    if (other != zone)
                    {
                        var edge = ((long)index << 1) | 0L;
                        boundary[zone].Add(edge);
                        boundary[other].Add(edge);
                    }
                }

                if (y < by - 1)
                {
                    var other = (int)model.Blocks[index + bx];
                    if (other != zone)
                    {
                        var edge = ((long)index << 1) | 1L;
                        boundary[zone].Add(edge);
                        boundary[other].Add(edge);
                    }
                }
            }
        }

        double max = 0;
        var pair = string.Empty;
        var over = 0;

        for (var i = 0; i < boundary.Length; i++)
        {
            for (var j = i + 1; j < boundary.Length; j++)
            {
                if (boundary[i].Count == 0 || boundary[j].Count == 0)
                    continue;

                var intersection = 0;
                foreach (var edge in boundary[i])
                {
                    if (boundary[j].Contains(edge))
                        intersection++;
                }

                var union = boundary[i].Count + boundary[j].Count - intersection;
                var jaccard = union == 0 ? 0 : (double)intersection / union;

                if (jaccard > max)
                {
                    max = jaccard;
                    pair = $"{Zones.Name((Zone)i)}/{Zones.Name((Zone)j)}";
                }

                if (jaccard > JaccardThreshold)
                    over++;
            }
        }

        return (max, pair, over);
    }

    // ── §2 the ring generator, as the "before" baseline ──────────────────────

    /// <summary>
    /// The study's own "ring generator" (§2): nested thresholds on ONE distance scalar
    /// (<c>d &lt; 0.25 → core, &lt; 0.5 → dense, …</c>). Measured with the same §14.1 radial-entropy metric,
    /// it is the "before" that shows the complaint is real and that the argmax world is not accidentally
    /// still a ring system. A nested-threshold classifier scores near zero: every radius is one class.
    /// </summary>
    public static (double MeanEntropy, int WorstLowRadii) RingBaseline(SettlementSitingModel siting)
    {
        var world = siting.Terrain.Grid.World;
        double sum = 0;
        var samples = 0;
        var worst = 0;

        foreach (var s in siting.Settlements)
        {
            if (s.Rank < Rank.Town || s.Radius < 96)
                continue;

            var low = 0;
            for (var i = 0; i < Radii; i++)
            {
                var radius = s.Radius * (i + 1) / Radii;
                var tally = new Dictionary<int, int>();
                var n = 0;

                for (var a = 0; a < Angles; a++)
                {
                    var angle = Math.Tau * a / Angles;
                    var x = (int)Math.Round(s.X + Math.Cos(angle) * radius);
                    var y = (int)Math.Round(s.Y + Math.Sin(angle) * radius);
                    if (!world.Contains(new TileCoord(x, y)))
                        continue;

                    var ring = RingClass(s, x, y);
                    tally[ring] = tally.GetValueOrDefault(ring) + 1;
                    n++;
                }

                if (n == 0)
                    continue;

                var entropy = 0.0;
                foreach (var count in tally.Values)
                {
                    var p = (double)count / n;
                    entropy -= p * Math.Log(p);
                }

                var normalised = entropy / Math.Log(5);
                sum += normalised;
                samples++;
                if (normalised < LowEntropyThreshold)
                    low++;
            }

            worst = Math.Max(worst, low);
        }

        return (samples == 0 ? 0 : sum / samples, worst);
    }

    private static int RingClass(SettlementRecord s, int x, int y)
    {
        var dx = x - s.X;
        var dy = y - s.Y;
        var d = Math.Sqrt((double)dx * dx + (double)dy * dy) / s.Radius;
        if (d < 0.25) return 0;
        if (d < 0.5) return 1;
        if (d < 0.75) return 2;
        if (d < 1.0) return 3;
        return 4;
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static int FloorDiv(int value, int divisor)
    {
        var q = value / divisor;
        if (value % divisor != 0 && (value < 0) != (divisor < 0))
            q--;
        return q;
    }

    private static (int[] Labels, int Count) LabelComponents(
        LandUseModel model, Zone zone, int bx0, int bx1, int by0, int by1)
    {
        if (bx1 < 0) bx1 = model.BlocksX - 1;
        if (by1 < 0) by1 = model.BlocksY - 1;

        var labels = new int[model.Blocks.Length];
        var count = 0;
        var stack = new Stack<int>();

        for (var y = by0; y <= by1; y++)
        {
            for (var x = bx0; x <= bx1; x++)
            {
                var index = y * model.BlocksX + x;
                if (labels[index] != 0 || model.Blocks[index] != zone)
                    continue;

                count++;
                stack.Push(index);
                labels[index] = count;

                while (stack.Count > 0)
                {
                    var current = stack.Pop();
                    var cx = current % model.BlocksX;
                    var cy = current / model.BlocksX;

                    TryLabel(model, labels, stack, zone, cx - 1, cy, count, bx0, bx1, by0, by1);
                    TryLabel(model, labels, stack, zone, cx + 1, cy, count, bx0, bx1, by0, by1);
                    TryLabel(model, labels, stack, zone, cx, cy - 1, count, bx0, bx1, by0, by1);
                    TryLabel(model, labels, stack, zone, cx, cy + 1, count, bx0, bx1, by0, by1);
                }
            }
        }

        return (labels, count);
    }

    private static void TryLabel(
        LandUseModel model, int[] labels, Stack<int> stack, Zone zone, int x, int y, int label,
        int bx0, int bx1, int by0, int by1)
    {
        if (x < bx0 || x > bx1 || y < by0 || y > by1)
            return;

        var index = y * model.BlocksX + x;
        if (labels[index] == 0 && model.Blocks[index] == zone)
        {
            labels[index] = label;
            stack.Push(index);
        }
    }
}
