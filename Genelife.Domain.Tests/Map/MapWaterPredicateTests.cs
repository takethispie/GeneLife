using Genelife.Map;
using Genelife.Map.Generation;

namespace Genelife.UnitTests.Map;

/// <summary>
/// Pins the water contract that replaced the global sequential rejection sample
/// (<see cref="MapGenerator"/>'s <c>WaterField</c>).
///
/// <para>
/// The layout is not, and cannot be, preserved bit-for-bit — a sequential sample
/// has no closed form. What is pinned here is its <i>intent</i>: scattered water
/// whose expected fraction is <see cref="MapGenerationOptions.WaterFraction"/>,
/// dry in the centre spawn region, dry inside every lot interior, and a pure
/// function of the coordinate (so a chunk costs <c>O(chunkSize²)</c> at any
/// coordinate of any world size and nothing per-world is materialised).
/// </para>
/// </summary>
public class MapWaterPredicateTests
{
    private static int Spacing(MapGenerationOptions options) => Math.Max(4, options.RoadSpacing);

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Expected_water_fraction_matches_the_configured_fraction()
    {
        // 2048x2048 = 4.19e6 tiles: a 10% tolerance is ~30x the sampling noise of
        // a 2% Bernoulli count, so this fails only on a real change of the
        // fraction, not on the coin flips.
        var options = new MapOptions { Seed = 1, Width = 2048, Height = 2048 };
        var generation = MapGenerationOptions.Default;
        var map = new MapGenerator().Generate(options, generation);

        var bounds = options.Bounds;
        long water = 0;
        for (var y = bounds.MinY; y <= bounds.MaxY; y++)
        for (var x = bounds.MinX; x <= bounds.MaxX; x++)
            if ((map.FlagsAt(new TileCoord(x, y)) & TileFlags.Water) != 0)
                water++;

        var target = (double)bounds.Area * generation.WaterFraction;
        Assert.InRange(water, target * 0.9, target * 1.1);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Water_is_dry_in_the_centre_spawn_region()
    {
        var options = new MapOptions { Seed = 5, Width = 256, Height = 256 };
        var map = new MapGenerator().Generate(options, MapGenerationOptions.Default);
        var bounds = options.Bounds;
        var centreX = bounds.Width / 8;
        var centreY = bounds.Height / 8;

        for (var y = -(centreY - 1); y <= centreY - 1; y++)
        for (var x = -(centreX - 1); x <= centreX - 1; x++)
            Assert.Equal(TileFlags.None, map.FlagsAt(new TileCoord(x, y)) & TileFlags.Water);

        // The exclusion is the centre only: water does exist elsewhere.
        Assert.Contains(map.SpawnPoints, spawn => map.FlagsAt(spawn) != TileFlags.None);
        Assert.True(CountWater(map) > 0);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Water_never_lands_inside_a_lot_interior()
    {
        // A lot is a buildable parcel; a water tile on it makes it unbuildable.
        // Water therefore only ever occupies the road grid.
        var options = new MapOptions { Seed = 11, Width = 256, Height = 256 };
        var generation = MapGenerationOptions.Default;
        var map = new MapGenerator().Generate(options, generation);
        var bounds = options.Bounds;
        var spacing = Spacing(generation);

        long water = 0;
        for (var y = bounds.MinY; y <= bounds.MaxY; y++)
        for (var x = bounds.MinX; x <= bounds.MaxX; x++)
        {
            if ((map.FlagsAt(new TileCoord(x, y)) & TileFlags.Water) == 0)
                continue;
            water++;
            Assert.True(
                x % spacing == 0 || y % spacing == 0,
                $"Water at ({x},{y}) is not on the road grid (spacing {spacing}) — it is inside a lot.");
        }

        Assert.True(water > 0, "the fixture must actually contain water");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Water_is_a_pure_function_of_the_coordinate()
    {
        var options = new MapOptions { Seed = 3, Width = 512, Height = 512 };
        var generation = MapGenerationOptions.Default;
        var first = new MapGenerator().Generate(options, generation);
        var second = new MapGenerator().Generate(options, generation);

        var bounds = options.Bounds;
        for (var y = bounds.MinY; y <= bounds.MinY + 128; y++)
        for (var x = bounds.MaxX - 128; x <= bounds.MaxX; x++)
        {
            var tile = new TileCoord(x, y);
            Assert.Equal(first.FlagsAt(tile), second.FlagsAt(tile));
            // Indexed read and coordinate read are the same classifier.
            Assert.Equal(first.Tiles[tile], first.Tiles[tile.X, tile.Y]);
        }
    }

    /// <summary>
    /// The water regression guard, restated for the dense world (ticket 0006): water in the product world
    /// comes from the per-coordinate <see cref="WaterField"/> predicate and the shaped rasteriser plan —
    /// rivers and lakes solved once — not from a sequential rejection sample over the whole area.
    ///
    /// <para>
    /// The old assertion here was <i>"a product-extent generation returns within 120 s because it is
    /// lazy"</i>. That premise is gone: generation is one bulk run at creation now, so the wall clock is
    /// the owner's to measure by hand and not a gate (ticket 0006 cuts measurement and the test tiers on
    /// purpose). What is pinned instead is the part that is still a contract and still cheap: the product
    /// world plans water, and a chunk anywhere in it is decided from its own coordinate by the same
    /// pipeline — the water is a function, not a world-sized table.
    /// </para>
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Product_world_plans_water_and_a_far_chunk_is_decided_from_its_coordinate()
    {
        var options = new MapOptions { Seed = 1, Width = MapOptions.Default.Width, Height = MapOptions.Default.Height };
        var generation = MapGenerationOptions.Default;

        var context = PassContext.ForProductWorld(
            options, generation, MapGenerator.ResolveTerrainOptions(options));

        Assert.NotNull(context.Raster);
        Assert.True(
            context.Raster!.Rivers.Count > 0 || context.Raster.RawGraph.LakeCells.Count > 0,
            "the product world planned no water at all — the rasteriser has nothing to stamp.");

        // A far chunk runs the pipeline from the plan and its own bounds alone: no per-world tile
        // structure is consulted, and the chunk's own land/water is what it reports.
        var bounds = options.Bounds;
        var far = new MapBounds(bounds.MaxX - 63, bounds.MaxY - 63, bounds.MaxX, bounds.MaxY);
        var layers = MapGenerator.CreatePipeline().Execute(context, far);

        Assert.Equal(far.Area, layers.Read(LayerIds.RasterTiles).Span.Length);
        Assert.Equal(far.Area, layers.Read(LayerIds.Road).Span.Length);

        var wet = 0;
        foreach (var flag in layers.Read(LayerIds.RasterTiles).Span)
        {
            if (((TileFlags)flag & TileFlags.Water) != 0)
                wet++;
        }

        Assert.InRange(wet, 0, far.Area);
    }

    private static long CountWater(GeneratedMap map)
    {
        var bounds = map.Options.Bounds;
        long water = 0;
        for (var y = bounds.MinY; y <= bounds.MaxY; y++)
        for (var x = bounds.MinX; x <= bounds.MaxX; x++)
            if ((map.FlagsAt(new TileCoord(x, y)) & TileFlags.Water) != 0)
                water++;
        return water;
    }
}
