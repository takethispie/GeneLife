namespace Genelife.Map.Generation.Terrain;

/// <summary>
/// The chunk-tier (Tier C) pass that turns the coarse terrain model into a per-tile
/// layer: each tile takes its coarse cell's biome.
///
/// <para>
/// World-generation passes 1–5 are solved once on the coarse grid
/// (<see cref="TerrainModelBuilder"/>); this pass is the sampling step
/// <c>00-architecture.md</c> §3 says turns them into tiles. It reads only the
/// immutable model on the <see cref="PassContext"/> and the tile's own coordinate,
/// never a neighbouring chunk's layer — so its output cannot depend on chunk size or
/// chunk order, which is exactly what the determinism harness proves.
/// </para>
///
/// <para>
/// The biome is taken from the nearest coarse cell here. The finer, bilinear-edged
/// reconstruction and the water/road composite belong to the rasteriser card (pass 9),
/// which is why this pass stops at the biome id.
/// </para>
/// </summary>
public sealed class TerrainSamplePass : IChunkPass
{
    public PassId Id => PassIds.TerrainSample;

    public int Version => 1;

    /// <summary>The model is global and immutable, so no halo is read.</summary>
    public int ReadRadius => 0;

    public LayerId Output => LayerIds.TerrainBiome;

    public void Apply(PassContext context, ChunkLayers layers)
    {
        var terrain = context.Terrain ?? throw new InvalidOperationException(
            "TerrainSamplePass needs a terrain context; build one with PassContext.ForTerrainWorld.");

        var dst = layers.GetOrAdd(Output);

        for (var y = dst.Bounds.MinY; y <= dst.Bounds.MaxY; y++)
        {
            for (var x = dst.Bounds.MinX; x <= dst.Bounds.MaxX; x++)
                dst[x, y] = (byte)terrain.BiomeAt(x, y);
        }
    }
}
