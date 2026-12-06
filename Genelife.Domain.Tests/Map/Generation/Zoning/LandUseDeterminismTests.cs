using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Settlement;
using Genelife.Map.Generation.Terrain;
using Genelife.Map.Generation.Zoning;

namespace Genelife.UnitTests.Map.Generation.Zoning;

/// <summary>
/// The zoning work must be deterministic across runs and across chunk sizes and chunk orders — the
/// card-1 harness (<see cref="DeterminismHarness"/>) is what proves it. The argmax of the per-class
/// fields, the §8.4 relaxation and the block quantisation all run once in the world-scale model, so the
/// sampled layer must not depend on how the world is cut up.
/// </summary>
public class LandUseDeterminismTests
{
    private const int Extent = 1024;

    private static readonly PassPipeline Pipeline = new(
        [new TerrainSamplePass(), new SettlementSitingPass(), new LandUsePass()]);

    private static PassContext Context() =>
        PassContext.ForZonedWorld(new MapOptions { Seed = 20261130, Width = Extent, Height = Extent });

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_zoned_world_is_identical_however_the_context_is_built()
    {
        var a = Context();
        var b = Context();

        Assert.Equal(a.Settlements!.Settlements.Length, b.Settlements!.Settlements.Length);
        Assert.Equal(a.LandUse!.Blocks, b.LandUse!.Blocks);
    }

    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(100)]
    public void Chunk_size_does_not_change_the_zone_map(int chunkSize)
    {
        var whole = DeterminismHarness.Render(Context(), Pipeline, Extent, ChunkOrder.RowMajor).Surface.Sha256Hex();
        var chunked = DeterminismHarness.Render(Context(), Pipeline, chunkSize, ChunkOrder.RowMajor).Surface.Sha256Hex();

        Assert.Equal(whole, chunked);
    }

    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(ChunkOrder.ColumnMajor, 0UL)]
    [InlineData(ChunkOrder.Shuffled, 1UL)]
    [InlineData(ChunkOrder.Shuffled, 42UL)]
    public void Chunk_order_does_not_change_the_zone_map(ChunkOrder order, ulong shuffleSeed)
    {
        var rowMajor = DeterminismHarness.Render(Context(), Pipeline, 32, ChunkOrder.RowMajor);
        var other = DeterminismHarness.Render(Context(), Pipeline, 32, order, shuffleSeed: shuffleSeed);

        Assert.True(
            rowMajor.Surface.ContentEquals(other.Surface, out var difference),
            $"{order} (seed {shuffleSeed}) produced a different world: {difference}");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_zone_layer_is_the_land_use_block_map()
    {
        var context = Context();
        var render = DeterminismHarness.Render(context, Pipeline, 32, ChunkOrder.RowMajor);

        for (var y = context.Bounds.MinY; y <= context.Bounds.MaxY; y += 5)
        for (var x = context.Bounds.MinX; x <= context.Bounds.MaxX; x += 5)
            Assert.Equal((byte)context.LandUse!.ClassifyAt(x, y), render.Surface[x, y]);
    }
}
