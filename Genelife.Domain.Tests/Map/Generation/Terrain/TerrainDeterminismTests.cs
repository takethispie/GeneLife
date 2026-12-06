using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Terrain;

namespace Genelife.UnitTests.Map.Generation.Terrain;

/// <summary>
/// The terrain work must be deterministic across runs and across chunk sizes and
/// chunk orders — the harness from card 1 (<see cref="DeterminismHarness"/>) is what
/// proves it. The coarse model is solved once and sampled per tile, so the sampled
/// layer must not depend on how the world was cut up.
/// </summary>
public class TerrainDeterminismTests
{
    private const int Extent = 512; // 32x32 coarse cells

    private static readonly PassPipeline Pipeline = new([new TerrainSamplePass()]);

    private static PassContext Context() =>
        PassContext.ForTerrainWorld(new MapOptions { Seed = 20261130, Width = Extent, Height = Extent });

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_coarse_model_is_identical_however_the_context_is_built()
    {
        var a = Context().Terrain!;
        var b = Context().Terrain!;

        Assert.Equal(a.ElevationDm, b.ElevationDm);
        Assert.Equal(a.Biome, b.Biome);
        Assert.Equal(a.Water, b.Water);
    }

    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(100)]
    public void Chunk_size_does_not_change_the_sampled_terrain(int chunkSize)
    {
        var whole = DeterminismHarness.Render(Context(), Pipeline, Extent, ChunkOrder.RowMajor).Surface.Sha256Hex();
        var chunked = DeterminismHarness.Render(Context(), Pipeline, chunkSize, ChunkOrder.RowMajor).Surface.Sha256Hex();

        Assert.Equal(whole, chunked);
    }

    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(ChunkOrder.ColumnMajor, 0UL)]
    [InlineData(ChunkOrder.Shuffled, 1UL)]
    [InlineData(ChunkOrder.Shuffled, 42UL)]
    [InlineData(ChunkOrder.Shuffled, 18446744073709551615UL)]
    public void Chunk_order_does_not_change_the_sampled_terrain(ChunkOrder order, ulong shuffleSeed)
    {
        var rowMajor = DeterminismHarness.Render(Context(), Pipeline, 32, ChunkOrder.RowMajor);
        var other = DeterminismHarness.Render(Context(), Pipeline, 32, order, shuffleSeed: shuffleSeed);

        Assert.True(
            rowMajor.Surface.ContentEquals(other.Surface, out var difference),
            $"{order} (seed {shuffleSeed}) produced a different world: {difference}");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_sampled_layer_is_the_coarse_biome_map()
    {
        var context = Context();
        var render = DeterminismHarness.Render(context, Pipeline, 32, ChunkOrder.RowMajor);

        // Every tile carries the biome of the coarse cell that contains it.
        for (var y = context.Bounds.MinY; y <= context.Bounds.MaxY; y += 7)
        for (var x = context.Bounds.MinX; x <= context.Bounds.MaxX; x += 7)
            Assert.Equal((byte)context.Terrain!.BiomeAt(x, y), render.Surface[x, y]);
    }
}
