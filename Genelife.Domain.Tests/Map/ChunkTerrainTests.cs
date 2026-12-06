using Genelife.Api.DTOs;
using Genelife.Map;

namespace Genelife.UnitTests.Map;

/// <summary>
/// Guards <see cref="ChunkTerrain.Dominant"/>'s O(1) fast path against the exact
/// per-tile scan it replaces. Every chunk of several world shapes — including the
/// 1-tile edge slivers a non-multiple-of-64 extent produces and the 4-tile
/// road-pitch floor — must agree with the scan, or the overview raster is wrong.
/// </summary>
public class ChunkTerrainTests
{
    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(256, 256, 24, 0.02f)]   // whole 4x4 chunk grid, default pitch
    [InlineData(257, 257, 24, 0.02f)]   // +1 -> 1-tile slivers on the far edge
    [InlineData(300, 180, 24, 0.02f)]   // partial edges on both axes
    [InlineData(64, 64, 4, 0.02f)]      // road-pitch floor: the road grid is ~44% of a chunk
    [InlineData(192, 64, 5, 0.5f)]      // dense road grid and a >50% water target
    [InlineData(2048, 2048, 24, 0.02f)] // larger sample of the uniform-exploit case
    public void Dominant_matches_the_exact_per_tile_scan(int width, int height, int roadSpacing, float waterFraction)
    {
        var options = new MapOptions { MapId = "w", Version = 1, Seed = 7, Width = width, Height = height };
        var generation = new MapGenerationOptions { RoadSpacing = roadSpacing, WaterFraction = waterFraction };
        var layout = new MapGenerator().Generate(options, generation);
        var bounds = options.Bounds;

        var columns = MapChunkProtocol.ChunksPerSide(width);
        var rows = MapChunkProtocol.ChunksPerSide(height);

        for (var cy = 0; cy < rows; cy++)
        {
            for (var cx = 0; cx < columns; cx++)
            {
                var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(
                    cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);

                var expected = BruteForceDominant(layout, minX, minY, maxX, maxY);
                var actual = ChunkTerrain.Dominant(layout, new MapBounds(minX, minY, maxX, maxY));

                Assert.True(expected == actual,
                    $"chunk ({cx},{cy}) [{minX},{minY}..{maxX},{maxY}]: scan={expected} fast={actual}");
            }
        }
    }

    /// <summary>
    /// The rects the grid never produces: a 1-tile-wide road column (its whole area
    /// is the road grid, so the O(1) shortcut must decline and scan), a rect inside
    /// the dry centre, and a rect poking outside the world (out-of-bounds "None").
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Dominant_falls_back_to_the_scan_for_shapes_the_shortcut_cannot_decide()
    {
        var options = new MapOptions { MapId = "w", Version = 1, Seed = 3, Width = 256, Height = 256 };
        var layout = new MapGenerator().Generate(options, MapGenerationOptions.Default);
        var bounds = options.Bounds;

        var roadTile = FindRoadTile(layout);
        Assert.NotNull(roadTile);
        var roadCell = new MapBounds(roadTile.Value.X, roadTile.Value.Y, roadTile.Value.X, roadTile.Value.Y);
        var rects = new[]
        {
            roadCell,
            new MapBounds(-3, -3, 3, 3),                                              // inside the no-water centre
            new MapBounds(bounds.MaxX, bounds.MaxY, bounds.MaxX + 8, bounds.MaxY + 8) // wholly outside
        };

        foreach (var rect in rects)
        {
            var expected = BruteForceDominant(layout, rect.MinX, rect.MinY, rect.MaxX, rect.MaxY);
            var actual = ChunkTerrain.Dominant(layout, rect);
            Assert.True(expected == actual, $"{rect}: scan={expected} fast={actual}");
        }

        // A single pipeline road tile is road by definition, so this proves the fallback
        // is really exercised (not silently short-cut) on the pipeline's road model.
        Assert.Equal("Road", ChunkTerrain.Dominant(layout, roadCell));
    }

    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(256, 256, 24, 0.02f)]   // whole 4x4 chunk grid, default pitch
    [InlineData(257, 257, 24, 0.02f)]   // +1 -> 1-tile slivers on the far edge
    [InlineData(300, 180, 24, 0.02f)]   // partial edges on both axes
    [InlineData(64, 64, 4, 0.02f)]      // road-pitch floor: the road grid is ~44% of a chunk
    [InlineData(2048, 2048, 24, 0.02f)] // larger sample of the uniform-exploit case
    public void BuiltTiles_is_close_to_the_exact_footprint(
        int width, int height, int roadSpacing, float waterFraction)
    {
        var options = new MapOptions { MapId = "w", Version = 1, Seed = 7, Width = width, Height = height };
        var generation = new MapGenerationOptions { RoadSpacing = roadSpacing, WaterFraction = waterFraction };
        var layout = new MapGenerator().Generate(options, generation);
        var bounds = options.Bounds;

        var columns = MapChunkProtocol.ChunksPerSide(width);
        var rows = MapChunkProtocol.ChunksPerSide(height);

        for (var cy = 0; cy < rows; cy++)
        {
            for (var cx = 0; cx < columns; cx++)
            {
                var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(
                    cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);
                var rect = new MapBounds(minX, minY, maxX, maxY);

                long exact = 0;
                for (var y = minY; y <= maxY; y++)
                {
                    for (var x = minX; x <= maxX; x++)
                    {
                        if ((layout.FlagsAt(new TileCoord(x, y)) & TileFlags.Road) != 0)
                            exact++;
                    }
                }

                var approx = ChunkTerrain.BuiltTiles(layout, rect);
                // The fast path is a density summary, not an exact footprint. The pipeline's
                // bound sums clipped band and junction areas, so a crossing is counted more
                // than once (the 30% over-count allowance); the legacy lattice's closed form
                // can miss a few tiles where a chunk straddles a region boundary (the 10%
                // under-count allowance, the tolerance the historical test used).
                Assert.True(approx >= exact - 0.10 * rect.Area,
                    $"chunk ({cx},{cy}): built {approx} is far below the exact road count {exact}");
                Assert.True(approx - exact <= 0.30 * rect.Area,
                    $"chunk ({cx},{cy}): built {approx} vs exact {exact} (over-count {approx - exact} of {rect.Area})");
            }
        }
    }

    /// <summary>
    /// The overview class boundaries: empty country is <c>Wild</c>, the coarse industrial
    /// lattice is <c>Sparse</c>, the dense residential lattice is <c>Settled</c>, and the
    /// core's arterials/rings (which push a chunk past the dense grid's own footprint) are
    /// <c>Dense</c>.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Classify_separates_empty_country_from_settlement()
    {
        Assert.Equal("None", ChunkTerrain.Classify(0, 0));
        Assert.Equal("Wild", ChunkTerrain.Classify(0, 4096));
        Assert.Equal("Sparse", ChunkTerrain.Classify(160, 4096));   // 3.9%
        Assert.Equal("Settled", ChunkTerrain.Classify(300, 4096));  // 7.3%
        Assert.Equal("Dense", ChunkTerrain.Classify(500, 4096));    // 12.2%
    }

    private static TileCoord? FindRoadTile(GeneratedMap layout)
    {
        var bounds = layout.Options.Bounds;
        for (var y = bounds.MinY; y <= bounds.MaxY; y++)
        {
            for (var x = bounds.MinX; x <= bounds.MaxX; x++)
            {
                if ((layout.FlagsAt(new TileCoord(x, y)) & TileFlags.Road) != 0)
                    return new TileCoord(x, y);
            }
        }

        return null;
    }

    private static string BruteForceDominant(GeneratedMap layout, int minX, int minY, int maxX, int maxY)
    {
        long land = 0, road = 0, water = 0, none = 0;
        for (var y = minY; y <= maxY; y++)
        {
            for (var x = minX; x <= maxX; x++)
            {
                var flags = layout.FlagsAt(new TileCoord(x, y));
                if ((flags & TileFlags.Water) != 0) water++;
                else if ((flags & TileFlags.Road) != 0) road++;
                else if ((flags & TileFlags.Land) != 0) land++;
                else none++;
            }
        }

        if (water >= road && water >= land && water >= none) return "Water";
        if (road >= land && road >= none) return "Road";
        if (land >= none) return "Land";
        return "None";
    }
}
