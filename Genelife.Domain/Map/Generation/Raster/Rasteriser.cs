using Genelife.Map.Generation.Terrain;

namespace Genelife.Map.Generation.Raster;

/// <summary>
/// Pass 9 — the rasteriser and dressing pass. It turns the sparse geometry
/// (river polylines, lake cells) and the coarse scalar fields into one dense
/// tile region:
/// <list type="bullet">
/// <item><description>stage 1 smoothing already ran on the bank curve (Chaikin, in <see cref="RasteriserPlan"/>);</description></item>
/// <item><description>this pass stamps the smoothed bands and applies the 2–3 tile raster cleanup — the second stage;</description></item>
/// <item><description>then it dresses every tile with biome, elevation, moisture, slope, land use, material and variant.</description></item>
/// </list>
/// <para>
/// Every output value is a pure function of <c>(plan, tile coordinate)</c>. The
/// cleanup is a local 2×2/3×3 rule over the raw mask, so a tile's value cannot
/// depend on which chunk or region it was rasterised in — the determinism
/// harness's chunk-size and chunk-order checks stay meaningful.
/// </para>
/// </summary>
public static class Rasteriser
{
    /// <summary>Salt for the shade-variant draw, so it never correlates with another pass.</summary>
    private const ushort VariantPurpose = 0x0D00;

    public static RasterWorld Rasterise(PassContext context, RasteriserPlan plan, MapBounds region)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(plan);

        var terrain = plan.Terrain;
        var raw = new RasterMask(region);
        StampWater(raw, plan, region);

        var world = new RasterWorld(region);
        var shore = new bool[region.Area];

        for (var y = region.MinY; y <= region.MaxY; y++)
        {
            for (var x = region.MinX; x <= region.MaxX; x++)
            {
                var index = world.Index(x, y);
                var rawKind = raw.WaterAt(x, y);
                var rawRiver = raw.RiverIdAt(x, y);

                world.RawWater[index] = rawKind;
                world.RawRiverId[index] = rawRiver;

                var kind = Cleanup(raw, plan, x, y, out var riverId);
                world.Water[index] = kind;
                world.RiverId[index] = riverId;

                world.Biome[index] = (byte)terrain.BiomeAt(x, y);
                world.ElevationDm[index] = terrain.ElevationDmAt(x, y);
                world.Moisture[index] = ToByte(terrain.PrecipitationMmAt(x, y) / 8);
                world.Slope[index] = SlopePercent(terrain, x, y);
                world.LandUse[index] = (byte)(context.LandUse?.ClassifyAt(x, y) ?? 0);
                world.Material[index] = (byte)terrain.MaterialAt(x, y);
                world.Variant[index] = (byte)(WorldRandom.Positional(context.Seed, PassIds.Raster, VariantPurpose, x, y) & 7);
            }
        }

        MarkShore(world, shore, plan.Options.ShoreBandTiles);
        DressShore(world, shore);

        return world;
    }

    // ── stage 2: the 2–3 tile raster cleanup ─────────────────────────────────

    /// <summary>
    /// The morphological cleanup over a 2–3 tile window. Two rules, both local:
    /// remove a single-tile water protrusion (a tip with at most one wet
    /// 4-neighbour, so removal can never split a river), and fill a single-tile
    /// notch so the inside corner squares off. Small lake components are exempt
    /// entirely (§10.2, invariant 4) — a 2–3 tile cleanup on a 4-tile pond deletes it.
    /// </summary>
    private static byte Cleanup(RasterMask raw, RasteriserPlan plan, int x, int y, out int riverId)
    {
        riverId = raw.RiverIdAt(x, y);

        if (IsSmallLake(plan, x, y))
            return raw.WaterAt(x, y);

        var kind = raw.WaterAt(x, y);
        if (kind == (byte)RasterWater.Dry)
        {
            if (raw.WetNeighbours4(x, y) >= 3 || raw.IsLandSoleIn2x2(x, y))
            {
                var majority = raw.MajorityWater(x, y, out var id);
                riverId = id;
                return (byte)majority;
            }

            riverId = 0;
            return 0;
        }

        // Only tips and isolated cells may be removed. A tile with two or more
        // 4-connected wet neighbours can be a bridge, and removing it would
        // split the river or orphan the tiles behind it — invariants 1 and 3.
        if (raw.WetNeighbours4(x, y) <= 1)
        {
            riverId = 0;
            return 0;
        }

        return kind;
    }

    private static bool IsSmallLake(RasteriserPlan plan, int x, int y)
    {
        var cell = plan.Terrain.Grid.CellOfTile(x, y);
        var small = plan.RawGraph.SmallLakeCell;
        return cell >= 0 && cell < small.Length && small[cell];
    }

    // ── stamping the raw bands ───────────────────────────────────────────────

    private static void StampWater(RasterMask raw, RasteriserPlan plan, MapBounds region)
    {
        foreach (var river in plan.Rivers)
        {
            var points = river.Points;
            for (var i = 0; i < points.Count - 1; i++)
            {
                var a = points[i];
                var b = points[i + 1];
                var width = Math.Max(a.Width, b.Width);
                var radius = Math.Max(width / 2.0, plan.Options.MinRiverWidth / 2.0);
                var minX = (int)Math.Floor(Math.Min(a.X, b.X) - radius) - 1;
                var maxX = (int)Math.Ceiling(Math.Max(a.X, b.X) + radius) + 1;
                var minY = (int)Math.Floor(Math.Min(a.Y, b.Y) - radius) - 1;
                var maxY = (int)Math.Ceiling(Math.Max(a.Y, b.Y) + radius) + 1;

                minX = Math.Max(minX, region.MinX);
                maxX = Math.Min(maxX, region.MaxX);
                minY = Math.Max(minY, region.MinY);
                maxY = Math.Min(maxY, region.MaxY);

                for (var y = minY; y <= maxY; y++)
                {
                    for (var x = minX; x <= maxX; x++)
                    {
                        if (DistanceToSegment(x + 0.5, y + 0.5, a.X, a.Y, b.X, b.Y) <= radius)
                            raw.Set(x, y, RasterWater.River, river.RiverId);
                    }
                }
            }
        }

        var cellSize = plan.Terrain.Grid.CellTiles;
        foreach (var cell in plan.RawGraph.LakeCells)
        {
            var cx = plan.Terrain.Grid.CellXOf(cell);
            var cy = plan.Terrain.Grid.CellYOf(cell);
            var minX = Math.Max(cx * cellSize, region.MinX);
            var maxX = Math.Min(cx * cellSize + cellSize - 1, region.MaxX);
            var minY = Math.Max(cy * cellSize, region.MinY);
            var maxY = Math.Min(cy * cellSize + cellSize - 1, region.MaxY);

            for (var y = minY; y <= maxY; y++)
            {
                for (var x = minX; x <= maxX; x++)
                    raw.Set(x, y, RasterWater.Lake);
            }
        }
    }

    private static double DistanceToSegment(double px, double py, double ax, double ay, double bx, double by)
    {
        var dx = bx - ax;
        var dy = by - ay;
        var lengthSquared = dx * dx + dy * dy;
        if (lengthSquared <= double.Epsilon)
        {
            var ox = px - ax;
            var oy = py - ay;
            return Math.Sqrt(ox * ox + oy * oy);
        }

        var t = ((px - ax) * dx + (py - ay) * dy) / lengthSquared;
        t = Math.Clamp(t, 0.0, 1.0);
        var nx = ax + t * dx - px;
        var ny = ay + t * dy - py;
        return Math.Sqrt(nx * nx + ny * ny);
    }

    // ── dressing ─────────────────────────────────────────────────────────────

    private static void MarkShore(RasterWorld world, bool[] shore, int band)
    {
        var bounds = world.Bounds;
        for (var y = bounds.MinY; y <= bounds.MaxY; y++)
        {
            for (var x = bounds.MinX; x <= bounds.MaxX; x++)
            {
                if (world.Water[world.Index(x, y)] == (byte)RasterWater.Dry)
                    continue;

                for (var dy = -band; dy <= band; dy++)
                {
                    for (var dx = -band; dx <= band; dx++)
                    {
                        var nx = x + dx;
                        var ny = y + dy;
                        if (!world.Contains(nx, ny))
                            continue;
                        var index = world.Index(nx, ny);
                        if (world.Water[index] == (byte)RasterWater.Dry)
                            shore[index] = true;
                    }
                }
            }
        }
    }

    private static void DressShore(RasterWorld world, bool[] shore)
    {
        for (var i = 0; i < shore.Length; i++)
        {
            if (!shore[i] || world.Water[i] != (byte)RasterWater.Dry)
                continue;

            var material = (MaterialId)world.Material[i];
            if (material is MaterialId.Rock or MaterialId.Scree or MaterialId.Snow)
                continue;

            world.Material[i] = (byte)MaterialId.Sand;
        }
    }

    private static byte SlopePercent(TerrainModel terrain, int x, int y)
    {
        var left = terrain.ElevationDmAt(x - 1, y);
        var right = terrain.ElevationDmAt(x + 1, y);
        var down = terrain.ElevationDmAt(x, y - 1);
        var up = terrain.ElevationDmAt(x, y + 1);
        var dx = Math.Abs(right - left) / 2.0;
        var dy = Math.Abs(up - down) / 2.0;
        var gradient = Math.Sqrt(dx * dx + dy * dy);
        return ToByte(gradient * 10.0);
    }

    private static byte ToByte(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);
}
