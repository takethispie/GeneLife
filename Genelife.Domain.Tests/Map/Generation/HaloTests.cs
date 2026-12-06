using Genelife.Map;
using Genelife.Map.Generation;

namespace Genelife.UnitTests.Map.Generation;

/// <summary>
/// P5 — the neighbourhood class: a chunk is materialised with a halo, the passes run over the padded region,
/// and the margin is discarded.
///
/// <para>
/// The production pipeline is all local passes today (<c>ReadRadius => 0</c>), so its halo resolves to 0 and
/// the machinery must be transparent to it. That is asserted here; the halo path itself is exercised with two
/// test-only passes — a positional base layer and a probe that reads its neighbours at exactly the declared
/// radius. Without those, a doubled-halo test would pass on an empty halo and prove nothing (the mistake
/// <c>CrossChunkDetectionTests</c> exists to prevent on the chunk boundary).
/// </para>
///
/// <para>
/// The exit criterion is the research doc's §8.5: generating a chunk with a <b>doubled</b> halo produces
/// identical interior tiles, so no neighbour state leaks beyond the declared radius.
/// </para>
/// </summary>
public class HaloTests
{
    private const int ProbeRadius = 8;

    // MapOptions centres the world: 256x256 is [-128..127]. Chunk64 is comfortably interior; EdgeChunk64
    // sits on the min corner, so its halo is clipped on two sides.
    private static readonly MapBounds Chunk64 = new(0, 0, 63, 63);
    private static readonly MapBounds EdgeChunk64 = new(-128, -128, -65, -65);

    private static PassContext Context256() =>
        PassContext.ForMap(new MapOptions { Width = 256, Height = 256 }, MapGenerationOptions.Default);

    private static (PassPipeline Pipeline, NeighbourProbePass Probe) ProbePipeline(int radius = ProbeRadius)
    {
        var probe = new NeighbourProbePass(radius);
        return (new PassPipeline([new PositionalLayerPass(), probe]), probe);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_production_pipeline_declares_no_halo()
    {
        var pipeline = MapGenerator.CreatePipeline();

        Assert.Equal(0, pipeline.DeclaredReadRadius);

        // ReadRadius is part of the pass manifest, and a manifest change makes P4 refuse an existing save
        // (regenerate the world). No production pass may start declaring a halo without that card.
        foreach (var segment in MapGenerator.ComputePassManifest().Split(';'))
        {
            var fields = segment.Split(':');
            Assert.True(fields.Length >= 5, $"unexpected manifest segment '{segment}'");
            Assert.Equal("0", fields[3]);
        }
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Doubled_halo_produces_identical_interior_tiles()
    {
        var context = Context256();
        var (pipeline, probe) = ProbePipeline();

        var single = pipeline.Execute(context, Chunk64, ProbeRadius);
        var seenSingle = probe.SeenBounds;
        var doubled = pipeline.Execute(context, Chunk64, ProbeRadius * 2);
        var seenDoubled = probe.SeenBounds;

        Assert.NotEqual(seenSingle, seenDoubled);
        Assert.Equal(Chunk64, single.Bounds);
        Assert.Equal(Chunk64, doubled.Bounds);

        var a = single.Read(probe.Output);
        var b = doubled.Read(probe.Output);

        for (var y = Chunk64.MinY; y <= Chunk64.MaxY; y++)
        for (var x = Chunk64.MinX; x <= Chunk64.MaxX; x++)
        {
            if (a[x, y] == b[x, y])
                continue;

            Assert.Fail(
                $"halo 2x{ProbeRadius} changed interior tile ({x},{y}) relative to halo {ProbeRadius}: " +
                $"{a[x, y]} vs {b[x, y]} — neighbour state leaked past the declared radius.");
        }
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Doubled_halo_produces_identical_interior_tiles_at_the_world_edge()
    {
        // A chunk on the world border has its padding clipped on that side. It must behave exactly like an
        // interior chunk: the halo never samples ground outside the world, so the edge is not an exception
        // (research §8.6) and the interior does not depend on how wide the halo is.
        var context = Context256();
        var (pipeline, probe) = ProbePipeline();

        var single = pipeline.Execute(context, EdgeChunk64, ProbeRadius);
        var doubled = pipeline.Execute(context, EdgeChunk64, ProbeRadius * 2);

        Assert.Equal(EdgeChunk64, single.Bounds);
        Assert.Equal(EdgeChunk64, doubled.Bounds);
        Assert.True(single.Read(probe.Output).Span.SequenceEqual(doubled.Read(probe.Output).Span),
            "padding past the world edge changed the interior tiles of an edge chunk");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_halo_is_materialised_at_the_declared_width()
    {
        var context = Context256();
        var (pipeline, probe) = ProbePipeline();

        pipeline.Execute(context, Chunk64, ProbeRadius);
        var single = probe.SeenBounds;

        pipeline.Execute(context, Chunk64, ProbeRadius * 2);
        var doubled = probe.SeenBounds;

        Assert.Equal(Chunk64.Width + 2 * ProbeRadius, single.Width);
        Assert.Equal(Chunk64.Height + 2 * ProbeRadius, single.Height);
        Assert.Equal(Chunk64.Width + 4 * ProbeRadius, doubled.Width);
        Assert.Equal(Chunk64.Height + 4 * ProbeRadius, doubled.Height);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Reading_past_the_declared_radius_throws()
    {
        // The declaration is the contract: the padded set is exactly chunk ± radius, so a read one tile
        // further fails at the buffer's bounds check instead of silently reaching a neighbour.
        var context = Context256();
        var leaky = new LeakyProbePass(ProbeRadius);
        var pipeline = new PassPipeline([new PositionalLayerPass(), leaky]);

        var exception = Assert.Throws<ChunkWriteOutOfBoundsException>(
            () => pipeline.Execute(context, Chunk64, ProbeRadius));

        Assert.Contains("owns only chunk", exception.Message);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_halo_pass_is_independent_of_chunk_size()
    {
        var context = Context256();
        var pipeline = ProbePipeline().Pipeline;

        var chunks32 = DeterminismHarness.Render(context, pipeline, 32, ChunkOrder.RowMajor);
        var chunks64 = DeterminismHarness.Render(context, pipeline, 64, ChunkOrder.RowMajor);

        Assert.True(chunks32.Surface.ContentEquals(chunks64.Surface, out var difference), difference);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_local_pipeline_is_unchanged_by_the_halo_path()
    {
        // The production passes read no neighbour: forcing a wide halo must not move a single tile. This is
        // the same transparency rule the store carries (README §5) applied to the halo machinery itself.
        var options = new MapOptions { Width = 256, Height = 256 };
        var context = PassContext.ForProductWorld(
            options, MapGenerationOptions.Default, MapGenerator.ResolveTerrainOptions(options));
        var pipeline = MapGenerator.CreatePipeline();

        var local = pipeline.Execute(context, Chunk64);
        var forced = pipeline.Execute(context, Chunk64, ProbeRadius * 2);

        Assert.Equal(Chunk64, local.Bounds);
        Assert.Equal(Chunk64, forced.Bounds);

        foreach (var layer in new[] { pipeline.TerminalLayer, LayerIds.Road })
        {
            Assert.True(
                local.Read(layer).Span.SequenceEqual(forced.Read(layer).Span),
                $"forcing a halo changed layer {layer} for a pipeline whose passes declare no read radius");
        }
    }

    /// <summary>
    /// P11: a local layer whose values are a pure function of the coordinate, so every chunk (and every halo
    /// width) sees the same world data. It is the layer the probe reads its neighbours from.
    /// </summary>
    private sealed class PositionalLayerPass : IChunkPass
    {
        public PassId Id => new(11);

        public int Version => 1;

        public int ReadRadius => 0;

        public LayerId Output => LayerIds.TerrainBiome;

        public void Apply(PassContext context, ChunkLayers layers)
        {
            var dst = layers.GetOrAdd(Output);
            for (var y = dst.Bounds.MinY; y <= dst.Bounds.MaxY; y++)
            for (var x = dst.Bounds.MinX; x <= dst.Bounds.MaxX; x++)
                dst[x, y] = (byte)(context.Random(Id, 1, x, y) & 0xFF);
        }
    }

    /// <summary>
    /// P12: the neighbourhood pass. It writes every tile it is handed, reading the four neighbours at exactly
    /// the declared radius, and clamps only at the outer edge of the padded set (a real kernel does the same).
    /// Because the interior is always a full radius away from that outer edge, a wider halo must not change it.
    /// </summary>
    private sealed class NeighbourProbePass : IChunkPass
    {
        private readonly int radius;

        public NeighbourProbePass(int radius) => this.radius = radius;

        public PassId Id => new(12);

        public int Version => 1;

        public int ReadRadius => radius;

        public LayerId Output => LayerIds.SettlementId;

        /// <summary>The padded region the pipeline handed this pass on its last run.</summary>
        public MapBounds SeenBounds { get; private set; }

        public void Apply(PassContext context, ChunkLayers layers)
        {
            SeenBounds = layers.Bounds;

            var src = layers.Read(LayerIds.TerrainBiome);
            var dst = layers.GetOrAdd(Output);
            var b = dst.Bounds;

            for (var y = b.MinY; y <= b.MaxY; y++)
            for (var x = b.MinX; x <= b.MaxX; x++)
            {
                var left = src[Math.Max(x - radius, b.MinX), y];
                var right = src[Math.Min(x + radius, b.MaxX), y];
                var up = src[x, Math.Max(y - radius, b.MinY)];
                var down = src[x, Math.Min(y + radius, b.MaxY)];
                dst[x, y] = (byte)(left ^ right ^ up ^ down);
            }
        }
    }

    /// <summary>
    /// Deliberately broken: declares <c>radius</c> but samples at <c>radius + 1</c> without clamping. The
    /// padded set does not extend that far, so the buffer must throw rather than serve a neighbour tile.
    /// </summary>
    private sealed class LeakyProbePass : IChunkPass
    {
        private readonly int radius;

        public LeakyProbePass(int radius) => this.radius = radius;

        public PassId Id => new(12);

        public int Version => 1;

        public int ReadRadius => radius;

        public LayerId Output => LayerIds.SettlementId;

        public void Apply(PassContext context, ChunkLayers layers)
        {
            var src = layers.Read(LayerIds.TerrainBiome);
            var dst = layers.GetOrAdd(Output);
            var b = dst.Bounds;

            for (var y = b.MinY; y <= b.MaxY; y++)
            for (var x = b.MinX; x <= b.MaxX; x++)
                dst[x, y] = src[x + radius + 1, y];
        }
    }
}
