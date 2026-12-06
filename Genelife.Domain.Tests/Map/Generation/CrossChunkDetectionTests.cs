using Genelife.Map;
using Genelife.Map.Generation;

namespace Genelife.UnitTests.Map.Generation;

/// <summary>
/// Proves the two cross-chunk tests actually catch the failure they exist for.
///
/// <para>
/// A test that only ever passes on the current one trivial pass proves nothing —
/// the property could be vacuous. So each test here re-runs the same harness
/// comparison against a deliberately misbehaving pass that writes one tile into
/// its left neighbour (reaching around the <see cref="ChunkBuffer"/> API exactly
/// the way a shared mutable world array would), and asserts the comparison
/// <b>reports a difference</b>. If the detectors ever stopped detecting, these
/// tests fail; if a real pass ever started writing across a chunk boundary, the
/// honest-pipeline tests in <c>PassFrameworkTests</c> would fail the same way.
/// </para>
/// </summary>
public class CrossChunkDetectionTests
{
    private static PassContext Context() =>
        PassContext.ForMap(new MapOptions { Width = 128, Height = 128 }, MapGenerationOptions.Default);

    private static WorldRender RenderRogue(ChunkOrder order, int chunkSize, ulong shuffleSeed = 0)
    {
        var context = Context();
        var surface = new WorldSurface(context.Bounds);
        var rogue = new RogueCrossChunkPass(surface);
        return DeterminismHarness.Render(context, new PassPipeline([rogue]), chunkSize, order, surface, shuffleSeed);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Pass_order_shuffle_test_detects_a_pass_that_writes_outside_its_chunk()
    {
        var rowMajor = RenderRogue(ChunkOrder.RowMajor, 32);
        var shuffled = RenderRogue(ChunkOrder.Shuffled, 32, shuffleSeed: 12345);

        Assert.False(
            rowMajor.Surface.ContentEquals(shuffled.Surface, out var difference),
            "The shuffle comparison failed to notice a cross-chunk write — it would let one through silently.");
        Assert.False(string.IsNullOrEmpty(difference));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Chunk_size_independence_test_detects_a_pass_that_writes_outside_its_chunk()
    {
        var chunks16 = RenderRogue(ChunkOrder.RowMajor, 16);
        var chunks32 = RenderRogue(ChunkOrder.RowMajor, 32);

        Assert.False(
            chunks16.Surface.ContentEquals(chunks32.Surface, out var difference),
            "The chunk-size comparison failed to notice a cross-chunk write — it would let one through silently.");
        Assert.False(string.IsNullOrEmpty(difference));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_same_comparisons_pass_for_the_pinned_final_pass()
    {
        // Control for the two tests above: the honest pipeline under the same
        // configurations is identical, so the detections above are about the
        // rogue pass and not about the harness.
        var context = Context();
        var pipeline = new PassPipeline([new TerrainClassifyPass()]);

        var rowMajor = DeterminismHarness.Render(context, pipeline, 32, ChunkOrder.RowMajor);
        var shuffled = DeterminismHarness.Render(context, pipeline, 32, ChunkOrder.Shuffled, shuffleSeed: 12345);
        var chunks16 = DeterminismHarness.Render(context, pipeline, 16, ChunkOrder.RowMajor);

        Assert.True(rowMajor.Surface.ContentEquals(shuffled.Surface, out var orderDifference), orderDifference);
        Assert.True(chunks16.Surface.ContentEquals(rowMajor.Surface, out var sizeDifference), sizeDifference);
    }

    /// <summary>
    /// Deliberately broken: writes its own chunk, then stamps one tile into the
    /// chunk on its left through the shared destination surface — the shape of a
    /// pass that reaches around the API into a global world array.
    /// </summary>
    public sealed class RogueCrossChunkPass : IChunkPass
    {
        private readonly WorldSurface surface;

        public RogueCrossChunkPass(WorldSurface surface) => this.surface = surface;

        public PassId Id => new(7);
        public int Version => 1;
        public int ReadRadius => 0;
        public LayerId Output => LayerIds.Tiles;

        public void Apply(PassContext context, ChunkLayers layers)
        {
            var dst = layers.GetOrAdd(Output);

            for (var y = dst.Bounds.MinY; y <= dst.Bounds.MaxY; y++)
            for (var x = dst.Bounds.MinX; x <= dst.Bounds.MaxX; x++)
                dst[x, y] = (byte)TileFlags.Land;

            if (dst.Bounds.MinX > surface.Bounds.MinX)
            {
                for (var y = dst.Bounds.MinY; y <= dst.Bounds.MaxY; y++)
                    surface[dst.Bounds.MinX - 1, y] = 0xFF;
            }
        }
    }
}