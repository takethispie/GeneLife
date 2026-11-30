using Genelife.Map.Generation.Terrain;

namespace Genelife.Map.Generation.Raster;

/// <summary>
/// The world-scale input to the rasteriser, solved once per world: the terrain
/// model, the river polylines after the <b>first</b> smoothing stage (Chaikin
/// corner-cutting on the bank curve), and the lake cells. The raster tier reads
/// this plan; it never re-solves the geometry per chunk.
/// </summary>
public sealed class RasteriserPlan
{
    private RasteriserPlan(
        TerrainModel terrain,
        RiverGraph rawGraph,
        IReadOnlyList<RiverPolyline> rivers,
        RasteriserOptions options)
    {
        Terrain = terrain;
        RawGraph = rawGraph;
        Rivers = rivers;
        Options = options;
    }

    public TerrainModel Terrain { get; }

    /// <summary>The graph as built from the flow network, before curve smoothing.</summary>
    public RiverGraph RawGraph { get; }

    /// <summary>River centrelines after stage 1 (Chaikin); the rasteriser stamps these.</summary>
    public IReadOnlyList<RiverPolyline> Rivers { get; }

    public RasteriserOptions Options { get; }

    public static RasteriserPlan Build(TerrainModel terrain, RasteriserOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(terrain);
        var resolved = options ?? RasteriserOptions.Default;
        var graph = RiverGraphBuilder.Build(terrain, resolved.SmallFeatureAreaTiles);

        var smoothed = new List<RiverPolyline>(graph.Rivers.Count);
        foreach (var river in graph.Rivers)
        {
            var points = ChaikinSmoother.Smooth(river.Points, resolved.ChaikinIterations);
            smoothed.Add(new RiverPolyline(river.RiverId, points));
        }

        return new RasteriserPlan(terrain, graph, smoothed, resolved);
    }
}
