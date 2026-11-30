namespace Genelife.Map.Generation.Roads;

/// <summary>
/// P8 "road network" — the chunk-tier pass that projects the world-scale <see cref="RoadNetworkModel"/>
/// to a per-tile road layer: <c>(byte)RoadClass + 1</c>, or 0 for non-road.
///
/// <para>
/// Like every chunk-tier pass here it reads no neighbouring tile and no chunk state — only the tile's
/// own coordinate and the world-scale model. That is what makes the road layer identical under any
/// chunk size or chunk order (the property the determinism harness proves) and what keeps
/// chunk-on-demand generation possible at the 16 000-tile extent.
/// </para>
/// </summary>
public sealed class RoadPass : IChunkPass
{
    public PassId Id => PassIds.RoadNetwork;

    public int Version => 1;

    public int ReadRadius => 0;

    public LayerId Output => LayerIds.Road;

    public void Apply(PassContext context, ChunkLayers layers)
    {
        var roads = context.Roads ?? throw new InvalidOperationException(
            "RoadPass needs a road context; build one with PassContext.ForRoadWorld.");

        var dst = layers.GetOrAdd(Output);

        for (var y = dst.Bounds.MinY; y <= dst.Bounds.MaxY; y++)
        {
            for (var x = dst.Bounds.MinX; x <= dst.Bounds.MaxX; x++)
            {
                var cls = roads.ClassAt(x, y);
                dst[x, y] = cls is null ? (byte)0 : (byte)((int)cls.Value + 1);
            }
        }
    }
}
