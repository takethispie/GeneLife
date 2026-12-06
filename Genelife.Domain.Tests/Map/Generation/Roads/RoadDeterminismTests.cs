using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Roads;
using Genelife.Map.Generation.Settlement;
using Genelife.Map.Generation.Terrain;
using Genelife.Map.Generation.Zoning;

namespace Genelife.UnitTests.Map.Generation.Roads;

/// <summary>
/// The road layer must be identical across runs, chunk sizes and chunk orders — the property the
/// card-1 determinism harness (<see cref="DeterminismHarness"/>) exists to prove, and the one that
/// keeps chunk-on-demand generation possible. The road model is solved once per world, so the sampled
/// layer must not depend on how the world is cut up.
/// </summary>
public class RoadDeterminismTests
{
    private const int Extent = 4096;

    private static readonly PassPipeline Pipeline = new(
        [new TerrainSamplePass(), new SettlementSitingPass(), new LandUsePass(), new RoadPass()]);

    private static PassContext Context() =>
        PassContext.ForRoadWorld(new MapOptions { Seed = 20261130, Width = Extent, Height = Extent });

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_road_layer_matches_the_model_classifier()
    {
        var context = Context();
        var render = DeterminismHarness.Render(context, Pipeline, 64, ChunkOrder.RowMajor);

        for (var y = context.Bounds.MinY; y <= context.Bounds.MaxY; y += 7)
        {
            for (var x = context.Bounds.MinX; x <= context.Bounds.MaxX; x += 7)
            {
                var cls = context.Roads!.ClassAt(x, y);
                var expected = cls is null ? (byte)0 : (byte)((int)cls.Value + 1);
                Assert.Equal(expected, render.Surface[x, y]);
            }
        }
    }

    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(100)]
    public void Chunk_size_does_not_change_the_road_layer(int chunkSize)
    {
        var whole = DeterminismHarness.Render(Context(), Pipeline, Extent, ChunkOrder.RowMajor).Surface.Sha256Hex();
        var chunked = DeterminismHarness.Render(Context(), Pipeline, chunkSize, ChunkOrder.RowMajor).Surface.Sha256Hex();

        Assert.Equal(whole, chunked);
    }

    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(ChunkOrder.ColumnMajor, 0UL)]
    [InlineData(ChunkOrder.Shuffled, 1UL)]
    [InlineData(ChunkOrder.Shuffled, 42UL)]
    public void Chunk_order_does_not_change_the_road_layer(ChunkOrder order, ulong shuffleSeed)
    {
        var rowMajor = DeterminismHarness.Render(Context(), Pipeline, 64, ChunkOrder.RowMajor);
        var other = DeterminismHarness.Render(Context(), Pipeline, 64, order, shuffleSeed: shuffleSeed);

        Assert.True(
            rowMajor.Surface.ContentEquals(other.Surface, out var difference),
            $"{order} (seed {shuffleSeed}) produced a different road layer: {difference}");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_same_seed_produces_the_same_road_layer_digest()
    {
        var digest = DeterminismHarness.Render(Context(), Pipeline, 64, ChunkOrder.RowMajor).Surface.Sha256Hex();
        var again = DeterminismHarness.Render(Context(), Pipeline, 64, ChunkOrder.RowMajor).Surface.Sha256Hex();

        Assert.Equal(digest, again);
        Assert.False(string.IsNullOrEmpty(digest));
    }
}
