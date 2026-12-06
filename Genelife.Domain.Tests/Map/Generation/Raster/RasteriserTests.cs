using System.Security.Cryptography;
using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Raster;
using Genelife.Map.Generation.Settlement;
using Genelife.Map.Generation.Terrain;
using Genelife.Map.Generation.Zoning;

namespace Genelife.UnitTests.Map.Generation.Raster;

/// <summary>
/// The rasteriser and dressing pass acceptance: the four riverbank invariants
/// hold on a generated world, the two-stage smoothing measurably reduces the
/// staircase, and the whole thing is deterministic and chunk-size independent.
/// </summary>
public class RasteriserTests
{
    private const int Extent = 512;

    /// <summary>
    /// The shipped 4,000-cell river threshold is sized for the 16 km canvas; at
    /// this 512-tile test extent the whole grid is only 32×32 = 1,024 coarse
    /// cells, so it can never produce a river. The threshold is scaled to 40
    /// cells (≈1 river per 40-cell basin) so the rasteriser is measured on a
    /// world that actually has rivers; the rasteriser itself is extent-independent.
    /// </summary>
    private static PassContext Context() =>
        PassContext.ForRasterWorld(
            new MapOptions { Seed = 20261130, Width = Extent, Height = Extent },
            terrainOptions: new TerrainOptions { MinRiverAreaCells = 40 });

    private static string Digest(RasterWorld world)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(world.Water);
        hash.AppendData(world.RawWater);
        hash.AppendData(world.Biome);
        hash.AppendData(world.Variant);
        foreach (var value in world.RiverId)
            hash.AppendData(BitConverter.GetBytes(value));
        foreach (var value in world.ElevationDm)
            hash.AppendData(BitConverter.GetBytes(value));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_four_riverbank_invariants_hold_on_a_generated_world()
    {
        var context = Context();
        var plan = context.Raster!;
        var world = Rasteriser.Rasterise(context, plan, context.Bounds);

        // A world with no rivers would make every invariant vacuously true.
        Assert.True(plan.Rivers.Count > 0, "the test world produced no rivers");
        Assert.True(world.WetTileCount > 0, "the test world produced no wet tiles");

        var report = RiverbankInvariants.Check(world, plan.Rivers);

        Assert.True(report.Ok, report.Describe());
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Stage_one_smoothing_reduces_the_staircase_before_rasterising()
    {
        var context = Context();
        var terrain = context.Terrain!;

        var unsmoothed = RasteriserPlan.Build(terrain, new RasteriserOptions { ChaikinIterations = 0 });
        var smoothed = RasteriserPlan.Build(terrain, new RasteriserOptions { ChaikinIterations = 2 });

        var raw = Rasteriser.Rasterise(context, unsmoothed, context.Bounds);
        var smooth = Rasteriser.Rasterise(context, smoothed, context.Bounds);

        Assert.True(raw.WetTileCount > 0, "the test world produced no wet tiles");

        var rawMetric = RiverbankInvariants.BoundaryPerimeter(RiverbankInvariants.ToMask(raw, smoothed: false));
        var smoothMetric = RiverbankInvariants.BoundaryPerimeter(RiverbankInvariants.ToMask(smooth, smoothed: false));

        Assert.True(
            smoothMetric < rawMetric,
            $"stage 1 should reduce the bank perimeter: raw {rawMetric}, smoothed {smoothMetric} "
            + $"(rivers {unsmoothed.Rivers.Count}/{smoothed.Rivers.Count}, "
            + $"wet {raw.WetTileCount}/{smooth.WetTileCount})");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Stage_two_raster_cleanup_reduces_the_staircase_again()
    {
        var context = Context();
        var plan = context.Raster!;
        var world = Rasteriser.Rasterise(context, plan, context.Bounds);

        var rawMetric = RiverbankInvariants.StaircaseMetric(RiverbankInvariants.ToMask(world, smoothed: false));
        var cleanMetric = RiverbankInvariants.StaircaseMetric(RiverbankInvariants.ToMask(world, smoothed: true));

        Assert.True(
            cleanMetric < rawMetric,
            $"stage 2 should reduce the staircase again: raw {rawMetric}, clean {cleanMetric}");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_raster_grid_is_deterministic_across_contexts()
    {
        var a = Context();
        var b = Context();

        var worldA = Rasteriser.Rasterise(a, a.Raster!, a.Bounds);
        var worldB = Rasteriser.Rasterise(b, b.Raster!, b.Bounds);

        Assert.Equal(Digest(worldA), Digest(worldB));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Every_rasterised_tile_carries_the_six_declared_fields()
    {
        var context = Context();
        var world = Rasteriser.Rasterise(context, context.Raster!, context.Bounds);

        // Bounds are centred on the origin ([-256..255]), so the tile at the
        // centre of the extent is not Extent/2; address it through the bounds.
        var tile = world.TileAt(world.Bounds.MinX + Extent / 2, world.Bounds.MinY + Extent / 2);

        Assert.InRange(tile.Water, RasterWater.Dry, RasterWater.Marsh);
        Assert.InRange(tile.RiverId, 0, int.MaxValue);
        Assert.InRange(tile.Biome, (byte)0, (byte)255);
        Assert.InRange(tile.Moisture, (byte)0, (byte)255);
        Assert.InRange(tile.Slope, (byte)0, (byte)255);
        Assert.InRange(tile.LandUse, (byte)0, (byte)255);
        Assert.InRange(tile.Variant, (byte)0, (byte)7);
    }

    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(128)]
    public void Chunk_size_does_not_change_the_rasterised_world(int chunkSize)
    {
        var context = Context();
        var pipeline = new PassPipeline(new IChunkPass[]
        {
            new TerrainSamplePass(),
            new SettlementSitingPass(),
            new LandUsePass(),
            new RasteriserPass()
        });

        var whole = DeterminismHarness.Render(context, pipeline, Extent, ChunkOrder.RowMajor).Surface.Sha256Hex();
        var chunked = DeterminismHarness.Render(context, pipeline, chunkSize, ChunkOrder.RowMajor).Surface.Sha256Hex();

        Assert.Equal(whole, chunked);
    }

    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(ChunkOrder.ColumnMajor, 0UL)]
    [InlineData(ChunkOrder.Shuffled, 1UL)]
    [InlineData(ChunkOrder.Shuffled, 42UL)]
    public void Chunk_order_does_not_change_the_rasterised_world(ChunkOrder order, ulong shuffleSeed)
    {
        var context = Context();
        var pipeline = new PassPipeline(new IChunkPass[]
        {
            new TerrainSamplePass(),
            new SettlementSitingPass(),
            new LandUsePass(),
            new RasteriserPass()
        });

        var rowMajor = DeterminismHarness.Render(context, pipeline, 64, ChunkOrder.RowMajor).Surface.Sha256Hex();
        var other = DeterminismHarness.Render(context, pipeline, 64, order, shuffleSeed: shuffleSeed).Surface.Sha256Hex();

        Assert.Equal(rowMajor, other);
    }
}
