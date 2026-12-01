using Genelife.Map.Generation.Terrain;

namespace Genelife.Map.Generation.Raster;

/// <summary>
/// One point on a river's centreline, in tile space. <see cref="Width"/> is the
/// river's full width in tiles at that point (the rasteriser stamps a band of
/// this width, so a value below 3 would violate the study's minimum-width
/// invariant).
/// </summary>
public readonly record struct RiverPoint(double X, double Y, double Width);

/// <summary>
/// A river reach as a centreline polyline. The builder derives these from the
/// coarse terrain model's flow graph (<c>Downstream</c> over the river cells),
/// and the rasteriser's first smoothing stage runs Chaikin corner-cutting over
/// the points before the band is stamped
/// (<c>docs/research/world-generation/README.md</c> §10.2, stage 1).
/// </summary>
public sealed class RiverPolyline
{
    public RiverPolyline(int riverId, IReadOnlyList<RiverPoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        RiverId = riverId;
        Points = points;
    }

    /// <summary>1-based id; 0 is reserved for "not water".</summary>
    public int RiverId { get; }

    public IReadOnlyList<RiverPoint> Points { get; }

    /// <summary>The widest point on the reach, in tiles.</summary>
    public double MaxWidth
    {
        get
        {
            var max = 0.0;
            for (var i = 0; i < Points.Count; i++)
                max = Math.Max(max, Points[i].Width);
            return max;
        }
    }
}

/// <summary>
/// The sparse water geometry the rasteriser consumes: river centrelines plus the
/// coarse cells that are lakes. Built once per world from the terrain model, it
/// is the "geometry tier" hand-off into the raster tier.
/// </summary>
public sealed class RiverGraph
{
    public RiverGraph(
        IReadOnlyList<RiverPolyline> rivers,
        IReadOnlyList<int> lakeCells,
        bool[] smallLakeCell,
        CoarseGrid grid)
    {
        Rivers = rivers;
        LakeCells = lakeCells;
        SmallLakeCell = smallLakeCell;
        Grid = grid;
    }

    public IReadOnlyList<RiverPolyline> Rivers { get; }

    /// <summary>Coarse-cell indices whose <see cref="WaterClass"/> is <see cref="WaterClass.Lake"/>.</summary>
    public IReadOnlyList<int> LakeCells { get; }

    /// <summary>Per coarse-cell index: true when the lake component is too small to smooth.</summary>
    public bool[] SmallLakeCell { get; }

    public CoarseGrid Grid { get; }

    public int RiverCount => Rivers.Count;
}

/// <summary>
/// Turns the terrain model's flow graph into river polylines. The flow graph's
/// <c>Downstream</c> array is a spanning tree over river cells, so walking it
/// from each source produces one reach per branch; a reach that meets an
/// already-walked cell ends at that confluence point.
/// </summary>
public static class RiverGraphBuilder
{
    public static RiverGraph Build(TerrainModel terrain, int smallFeatureAreaTiles = 25)
    {
        ArgumentNullException.ThrowIfNull(terrain);

        var grid = terrain.Grid;
        var count = grid.CellCount;
        var water = terrain.Water;
        var downstream = terrain.Downstream;
        var widths = terrain.RiverWidthTiles;

        var isRiver = new bool[count];
        for (var i = 0; i < count; i++)
            isRiver[i] = water[i] == WaterClass.River;

        var upstream = new int[count];
        for (var i = 0; i < count; i++)
        {
            if (!isRiver[i])
                continue;
            var next = downstream[i];
            if (next >= 0 && next < count && isRiver[next])
                upstream[next]++;
        }

        var sources = new List<int>();
        for (var i = 0; i < count; i++)
        {
            if (isRiver[i] && upstream[i] == 0)
                sources.Add(i);
        }

        // A pure cycle has no source; start from the first river cell so the
        // world still gets a reach instead of silently losing the water.
        if (sources.Count == 0)
        {
            for (var i = 0; i < count; i++)
            {
                if (isRiver[i])
                {
                    sources.Add(i);
                    break;
                }
            }
        }

        var visited = new bool[count];
        var rivers = new List<RiverPolyline>();
        var riverId = 0;

        foreach (var source in sources)
        {
            if (visited[source])
                continue;

            var points = new List<RiverPoint>();
            var current = source;
            visited[current] = true;

            while (true)
            {
                points.Add(PointAt(grid, current, widths));

                var next = downstream[current];
                if (next < 0 || next >= count || !isRiver[next])
                    break;

                var confluence = visited[next];
                if (confluence)
                {
                    points.Add(PointAt(grid, next, widths));
                    break;
                }

                visited[next] = true;
                current = next;
            }

            if (points.Count >= 2)
                rivers.Add(new RiverPolyline(++riverId, points));
        }

        var lakeCells = new List<int>();
        for (var i = 0; i < count; i++)
        {
            if (water[i] == WaterClass.Lake)
                lakeCells.Add(i);
        }

        var smallLakeCell = MarkSmallLakeComponents(grid, water, lakeCells, smallFeatureAreaTiles);

        return new RiverGraph(rivers, lakeCells, smallLakeCell, grid);
    }

    private static RiverPoint PointAt(CoarseGrid grid, int cell, ushort[] widths)
    {
        var cellX = grid.CellXOf(cell);
        var cellY = grid.CellYOf(cell);
        var width = widths[cell] == 0 ? 3.0 : widths[cell];
        return new RiverPoint(grid.CentreTileX(cellX), grid.CentreTileY(cellY), width);
    }

    /// <summary>
    /// A lake component is "small" when its tile area is below the exempt
    /// threshold. The smoothing must skip these (a 2–3 tile cleanup on a 4-tile
    /// pond deletes it — §10.2's fourth invariant).
    /// </summary>
    private static bool[] MarkSmallLakeComponents(
        CoarseGrid grid,
        WaterClass[] water,
        List<int> lakeCells,
        int smallFeatureAreaTiles)
    {
        var count = grid.CellCount;
        var small = new bool[count];
        if (lakeCells.Count == 0)
            return small;

        var cellArea = (long)grid.CellTiles * grid.CellTiles;
        var seen = new bool[count];
        var stack = new Stack<int>();

        foreach (var start in lakeCells)
        {
            if (seen[start])
                continue;

            var component = new List<int>();
            stack.Push(start);
            seen[start] = true;

            while (stack.Count > 0)
            {
                var cell = stack.Pop();
                component.Add(cell);

                var cellX = grid.CellXOf(cell);
                var cellY = grid.CellYOf(cell);
                PushIfLake(cellX - 1, cellY);
                PushIfLake(cellX + 1, cellY);
                PushIfLake(cellX, cellY - 1);
                PushIfLake(cellX, cellY + 1);
            }

            if ((long)component.Count * cellArea < smallFeatureAreaTiles)
            {
                foreach (var cell in component)
                    small[cell] = true;
            }
        }

        return small;

        void PushIfLake(int cellX, int cellY)
        {
            if (!grid.ContainsCell(cellX, cellY))
                return;
            var cell = grid.Index(cellX, cellY);
            if (water[cell] != WaterClass.Lake || seen[cell])
                return;
            seen[cell] = true;
            stack.Push(cell);
        }
    }
}
