using System.Security.Cryptography;
using Genelife.Map;
using Genelife.Map.Generation;

namespace Genelife.UnitTests.Map.Generation;

/// <summary>
/// The walking-skeleton acceptance gate: the pass framework reproduces today's
/// world byte-for-byte, and the two cross-chunk tests exist and pass for the
/// pinned final pass.
///
/// <para>
/// The digest <c>48EBA3C6…</c> is the one <c>MapGenerationGoldenTests</c> pins for
/// a 256×256 default world — the same world, computed here through 32×32 chunks
/// instead of lazily per tile. If that number moves, the framework is wrong, not
/// the pin.
/// </para>
/// </summary>
public class PassFrameworkTests
{
    private const string Pinned256Digest = "48EBA3C6E233BD9DB4399018EC82AC2C2BCD914B83ACD98828F08D85310DFDF0";

    private static readonly PassPipeline PinnedPipeline = new([new TerrainClassifyPass()]);

    private static PassContext Context256() =>
        PassContext.ForMap(new MapOptions { Width = 256, Height = 256 }, MapGenerationOptions.Default);

    private static string LazyDigest(GeneratedMap map)
    {
        var bounds = map.Options.Bounds;
        var bytes = new byte[bounds.Area];
        var index = 0;
        for (var y = bounds.MinY; y <= bounds.MaxY; y++)
        for (var x = bounds.MinX; x <= bounds.MaxX; x++)
            bytes[index++] = (byte)map.FlagsAt(new TileCoord(x, y));

        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Pipeline_output_is_byte_identical_to_the_pinned_world()
    {
        var render = DeterminismHarness.Render(Context256(), PinnedPipeline, 32, ChunkOrder.RowMajor);

        Assert.Equal(Pinned256Digest, render.Surface.Sha256Hex());
    }

    /// <summary>
    /// <b>Scenario, not fast loop.</b> The assertion is "at the product extent the pipeline world IS the
    /// world", so it must build the product extent (16,000²) — minutes of CPU since generation became
    /// eager — and shrinking it would make <see cref="MapGenerator.UsesLotContract"/> true, i.e. change
    /// what is asserted.
    /// </summary>
    [Fact(Timeout = TestTimeouts.Scenario)]
    [Trait("Category", "Scenario")]
    public void Production_product_extent_tiles_are_the_pipeline_composition()
    {
        // At the product extent the pipeline world IS the world: the legacy lot contract is
        // absent (see MapGenerator.UsesLotContract), so the tile contract is exactly the
        // pipeline's raster layer plus the road bit - the same projection the game reads.
        var options = MapOptions.Default;
        var generation = MapGenerationOptions.Default;
        var map = new MapGenerator().Generate(options, generation);

        Assert.False(MapGenerator.UsesLotContract(options));
        Assert.Null(map.RoadNetwork);
        Assert.NotNull(map.PipelineRoads);

        var context = PassContext.ForProductWorld(
            options, generation, MapGenerator.ResolveTerrainOptions(options));
        var pipeline = MapGenerator.CreatePipeline();

        // The product extent is 16000² and a whole-world render is minutes of work in Debug,
        // so compare a bounded region around the origin - the world the client spawns into.
        var region = new MapBounds(-128, -128, 127, 127);
        var layers = pipeline.Execute(context, region);
        var raster = layers.Read(LayerIds.RasterTiles);
        var road = layers.Read(LayerIds.Road);

        for (var y = region.MinY; y <= region.MaxY; y++)
        for (var x = region.MinX; x <= region.MaxX; x++)
        {
            var value = (byte)raster[x, y];
            if (road[x, y] != 0)
                value |= (byte)TileFlags.Road;

            Assert.Equal((byte)map.FlagsAt(new TileCoord(x, y)), value);
        }
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Below_the_product_extent_the_world_carries_the_legacy_lot_contract()
    {
        // Below the product extent the 16 km-calibrated pipeline cannot give the legacy lot
        // layer (kept until P6) frontage on its lattice, so both road models are present and
        // the lot-lattice roads are laid. This is the case PassFrameworkTests cannot render
        // by composing the pipeline alone.
        var options = new MapOptions { Width = 256, Height = 256 };
        var map = new MapGenerator().Generate(options, MapGenerationOptions.Default);

        Assert.True(MapGenerator.UsesLotContract(options));
        Assert.NotNull(map.RoadNetwork);
        Assert.Null(map.PipelineRoads);

        // Buildings site on a lot only when one of its edges is a road; the legacy world
        // gives essentially every lot lattice frontage.
        Assert.True(map.Lots.Count > 0);
        var withFrontage = map.Lots.Count(lot => HasLegacyFrontage(map, lot));
        Assert.True(withFrontage > map.Lots.Count * 3 / 4,
            $"only {withFrontage}/{map.Lots.Count} lots have legacy frontage");
    }

    private static bool HasLegacyFrontage(GeneratedMap map, MapLot lot)
    {
        var network = map.RoadNetwork!;
        var b = lot.Bounds;
        for (var x = b.MinX; x <= b.MaxX; x++)
            if (network.IsLatticeRoad(x, b.MinY - 1) || network.IsSegmentRoad(x, b.MinY - 1) ||
                network.IsLatticeRoad(x, b.MaxY + 1) || network.IsSegmentRoad(x, b.MaxY + 1))
                return true;
        for (var y = b.MinY; y <= b.MaxY; y++)
            if (network.IsLatticeRoad(b.MinX - 1, y) || network.IsSegmentRoad(b.MinX - 1, y) ||
                network.IsLatticeRoad(b.MaxX + 1, y) || network.IsSegmentRoad(b.MaxX + 1, y))
                return true;
        return false;
    }

    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(100)]
    public void Chunk_size_does_not_change_the_world(int chunkSize)
    {
        var render = DeterminismHarness.Render(Context256(), PinnedPipeline, chunkSize, ChunkOrder.RowMajor);

        Assert.Equal(Pinned256Digest, render.Surface.Sha256Hex());
    }

    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(ChunkOrder.ColumnMajor, 0UL)]
    [InlineData(ChunkOrder.Shuffled, 1UL)]
    [InlineData(ChunkOrder.Shuffled, 2UL)]
    [InlineData(ChunkOrder.Shuffled, 18446744073709551615UL)]
    public void Pass_order_does_not_change_the_world(ChunkOrder order, ulong shuffleSeed)
    {
        var rowMajor = DeterminismHarness.Render(Context256(), PinnedPipeline, 32, ChunkOrder.RowMajor);
        var other = DeterminismHarness.Render(Context256(), PinnedPipeline, 32, order, shuffleSeed: shuffleSeed);

        Assert.True(
            rowMajor.Surface.ContentEquals(other.Surface, out var difference),
            $"{order} (seed {shuffleSeed}) produced a different world: {difference}");

        Assert.Equal(Pinned256Digest, other.Surface.Sha256Hex());
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Chunk_buffer_rejects_a_write_outside_the_chunk()
    {
        var buffer = new ChunkBuffer(LayerIds.Tiles, new MapBounds(0, 0, 31, 31));

        Assert.Throws<ChunkWriteOutOfBoundsException>(() => buffer[32, 0] = 1);
        Assert.Throws<ChunkWriteOutOfBoundsException>(() => buffer[-1, 0] = 1);
        Assert.Throws<ChunkWriteOutOfBoundsException>(() => buffer[0, 32] = 1);
        Assert.Throws<ChunkWriteOutOfBoundsException>(() => buffer[0, -1] = 1);

        // The corner is inside; this must not throw.
        buffer[31, 31] = 1;
        Assert.Equal(1, buffer[31, 31]);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_pass_that_writes_outside_its_chunk_fails_at_the_write()
    {
        var pipeline = new PassPipeline([new OutOfChunkWritePass()]);

        var exception = Assert.Throws<ChunkWriteOutOfBoundsException>(
            () => DeterminismHarness.Render(Context256(), pipeline, 32, ChunkOrder.RowMajor));

        Assert.Contains("Cross-chunk content must be emitted as a feature record", exception.Message);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Pipeline_rejects_out_of_order_pass_ids()
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            new PassPipeline([new RecordingPass(new PassId(9), LayerIds.Tiles), new RecordingPass(new PassId(3), new LayerId(2))]));

        Assert.Contains("strictly ascending", exception.Message);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Pipeline_rejects_two_writers_for_one_layer()
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            new PassPipeline([new RecordingPass(new PassId(3), LayerIds.Tiles), new RecordingPass(new PassId(9), LayerIds.Tiles)]));

        Assert.Contains("more than one writer", exception.Message);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Pipeline_rejects_an_empty_pass_list()
    {
        Assert.Throws<ArgumentException>(() => new PassPipeline([]));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Pipeline_runs_passes_in_declared_order_and_shares_layers_within_the_chunk()
    {
        var first = new RecordingPass(new PassId(3), new LayerId(2), fill: 7);
        var second = new RecordingPass(new PassId(9), LayerIds.Tiles, fill: 9, readLayer: new LayerId(2));
        var context = PassContext.ForMap(new MapOptions { Width = 8, Height = 8 });

        var layers = new PassPipeline([first, second]).Execute(context, context.Bounds);

        Assert.True(first.Executed);
        Assert.True(second.Executed);
        Assert.True(second.ReadSucceeded);
        Assert.Equal(7, layers.Read(new LayerId(2))[0, 0]);
        Assert.Equal(9, layers.Read(LayerIds.Tiles)[0, 0]);
    }

    /// <summary>A pass that breaks the own-chunk rule, used only to prove the framework catches it.</summary>
    public sealed class OutOfChunkWritePass : IChunkPass
    {
        public PassId Id => new(7);
        public int Version => 1;
        public int ReadRadius => 0;
        public LayerId Output => LayerIds.Tiles;

        public void Apply(PassContext context, ChunkLayers layers)
        {
            var dst = layers.GetOrAdd(Output);
            dst[dst.Bounds.MaxX + 1, dst.Bounds.MinY] = 1; // one tile past the right edge
        }
    }

    /// <summary>A well-behaved pass that records what the pipeline did, used for contract assertions.</summary>
    public sealed class RecordingPass : IChunkPass
    {
        private readonly byte fill;
        private readonly LayerId? readLayer;

        public RecordingPass(PassId id, LayerId output, byte fill = 1, LayerId? readLayer = null)
        {
            Id = id;
            Output = output;
            this.fill = fill;
            this.readLayer = readLayer;
        }

        public PassId Id { get; }
        public int Version => 1;
        public int ReadRadius => 0;
        public LayerId Output { get; }
        public bool Executed { get; private set; }
        public bool ReadSucceeded { get; private set; }

        public void Apply(PassContext context, ChunkLayers layers)
        {
            var dst = layers.GetOrAdd(Output);
            dst.Fill(fill);
            Executed = true;

            if (readLayer is { } layer)
            {
                var source = layers.Read(layer);
                ReadSucceeded = source[0, 0] == 7;
            }
        }
    }
}