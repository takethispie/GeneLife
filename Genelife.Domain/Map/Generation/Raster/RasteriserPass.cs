namespace Genelife.Map.Generation.Raster;

/// <summary>
/// P9 "rasterise + dress" — the per-tile pass. It reads the world-scale
/// <see cref="RasteriserPlan"/> (smoothed river centrelines and lake cells),
/// stamps the water bands, applies the second (raster) smoothing stage, and
/// dresses every tile with its biome, elevation, moisture, land use, slope,
/// material and shade variant.
///
/// <para>
/// The pass writes only the composite <see cref="TileFlags"/> byte layer, which is
/// what the client contract consumes. The richer per-tile fields are available
/// from <see cref="Rasteriser.Rasterise"/> directly for the measurement harness
/// and the invariant checks. Roads are a separate, later stream and are not
/// stamped here.
/// </para>
/// </summary>
public sealed class RasteriserPass : IChunkPass
{
    public PassId Id => PassIds.Raster;

    /// <summary>Bumped when the rasteriser's output changes for the same inputs.</summary>
    public int Version => 1;

    /// <summary>
    /// The rasteriser reads only the world-scale plan and the tile's own
    /// coordinate, so it needs no halo. The cleanup is a local 2×2/3×3 rule over
    /// the raw band, which keeps a tile's value independent of the chunk that
    /// happens to contain it.
    /// </summary>
    public int ReadRadius => 0;

    public LayerId Output => LayerIds.RasterTiles;

    public void Apply(PassContext context, ChunkLayers layers)
    {
        var plan = context.Raster ?? throw new InvalidOperationException(
            "RasteriserPass needs a raster context; build it with PassContext.ForRasterWorld.");

        var dst = layers.GetOrAdd(Output);

        // The cleanup and the shore dressing both look a couple of tiles past the
        // tile being written. Rasterise a margin and copy only the owned chunk so
        // the result is identical whichever chunk boundary contains the tile.
        var margin = plan.Options.CleanupWindowTiles + plan.Options.ShoreBandTiles + 2;
        var expanded = Expand(dst.Bounds, margin, context.Bounds);
        var world = Rasteriser.Rasterise(context, plan, expanded);

        for (var y = dst.Bounds.MinY; y <= dst.Bounds.MaxY; y++)
        {
            for (var x = dst.Bounds.MinX; x <= dst.Bounds.MaxX; x++)
                dst[x, y] = (byte)world.FlagsAt(x, y);
        }
    }

    private static MapBounds Expand(MapBounds region, int margin, MapBounds world) =>
        new(
            Math.Max(region.MinX - margin, world.MinX),
            Math.Max(region.MinY - margin, world.MinY),
            Math.Min(region.MaxX + margin, world.MaxX),
            Math.Min(region.MaxY + margin, world.MaxY));
}
