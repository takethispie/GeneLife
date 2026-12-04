namespace Genelife.Map.Generation.Zoning;

/// <summary>
/// P7 "land use" — the chunk-tier pass that samples the world-scale <see cref="LandUseModel"/>: each
/// tile takes the class of its block sampled at a domain-warped coordinate, so a district edge
/// meanders at tile scale instead of following the block lattice.
///
/// <para>
/// The argmax of the independent per-class fields, the §8.4 relaxation and the block map all run
/// once in <see cref="LandUseBuilder"/>; this pass only reads the shipped lattice, the tile's own
/// coordinate and the model's seed-derived warp. That is why the shipped zone map is identical under
/// any chunk size or chunk order — the property the determinism harness proves — and why the zoning
/// can be judged before any road exists.
/// </para>
/// </summary>
public sealed class LandUsePass : IChunkPass
{
    public PassId Id => PassIds.LandUse;

    /// <remarks>2 — the tile class is sampled through the tile-scale edge warp (generator version 14).</remarks>
    public int Version => 2;

    public int ReadRadius => 0;

    public LayerId Output => LayerIds.Zone;

    public void Apply(PassContext context, ChunkLayers layers)
    {
        var landUse = context.LandUse ?? throw new InvalidOperationException(
            "LandUsePass needs a land-use context; build one with PassContext.ForZonedWorld.");

        var dst = layers.GetOrAdd(Output);

        for (var y = dst.Bounds.MinY; y <= dst.Bounds.MaxY; y++)
        {
            for (var x = dst.Bounds.MinX; x <= dst.Bounds.MaxX; x++)
                dst[x, y] = (byte)landUse.ClassifyAt(x, y);
        }
    }
}
