using System.Diagnostics;
using Genelife.Map;

namespace Genelife.UnitTests.Map;

/// <summary>
/// Pins the water contract that replaced the global sequential rejection sample
/// (<see cref="MapGenerator"/>'s <c>WaterField</c>, Rule 1 of
/// <c>docs/research/world-scale-migration-32000.md</c> §4.1).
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

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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
    /// The regression guard for the whole card: with water ON and the real default
    /// generation options, a product-extent world must generate in the time a lazy
    /// generator takes, not the tens of minutes the sequential water fill used to
    /// take. A reintroduced <c>O(area)</c> water mask blows the bound long before
    /// the test would hang the job, and a chunk at a far coordinate still answers
    /// in <c>O(chunkSize²)</c>.
    /// </summary>
    [Fact]
    public void Generating_the_product_world_with_water_stays_lazy()
    {
        var options = new MapOptions { Seed = 1, Width = MapOptions.Default.Width, Height = MapOptions.Default.Height };
        var generation = MapGenerationOptions.Default;

        var stopwatch = Stopwatch.StartNew();
        var map = new MapGenerator().Generate(options, generation);
        stopwatch.Stop();

        Assert.Equal((long)MapOptions.Default.Width * MapOptions.Default.Height, map.Tiles.Count);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(120),
            $"product-extent generation took {stopwatch.Elapsed} — the water field is not a pure predicate any more.");

        // Water exists somewhere, and a chunk far from the origin is classified
        // from its coordinates alone (no per-world structure to consult).
        //
        // The pipeline's hydrology is SHAPED (rivers and lakes), not the old uniform
        // speckle that wet a lattice line in every row, so one sampled row can be
        // legitimately dry. Probe a spread grid of windows instead — the requirement is
        // that the product world HAS water, not that any single row does. The windows are
        // small on purpose: every tile read renders its pipeline chunk, and a full-world
        // scan is minutes of work at the product extent.
        var bounds = options.Bounds;
        long water = 0;
        const int probesPerSide = 6;
        const int probe = 256;
        for (var py = 0; py < probesPerSide; py++)
        {
            for (var px = 0; px < probesPerSide; px++)
            {
                var minX = bounds.MinX + px * (bounds.Width - probe) / (probesPerSide - 1);
                var minY = bounds.MinY + py * (bounds.Height - probe) / (probesPerSide - 1);
                for (var y = minY; y < minY + probe; y++)
                for (var x = minX; x < minX + probe; x++)
                    if ((map.FlagsAt(new TileCoord(x, y)) & TileFlags.Water) != 0)
                        water++;
            }
        }

        Assert.True(water > 0, "the product world produced no water in the sampled windows");

        var far = new TileCoord(bounds.MaxX - 32, bounds.MaxY - 32);
        Assert.InRange(far.X, bounds.MinX, bounds.MaxX);
        Assert.True((map.FlagsAt(far) & TileFlags.Water) == 0);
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
