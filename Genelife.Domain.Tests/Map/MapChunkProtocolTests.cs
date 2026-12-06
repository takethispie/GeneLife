using System.Text.Json;
using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Genelife.Housing;
using Genelife.Map;
using Genelife.Map.Generation.Palette;

namespace Genelife.UnitTests.Map;

/// <summary>
/// Guards the viewport snapshot protocol: the chunk grid is a clean division of
/// the world, a chunk's runs cover its tiles exactly and are byte-stable for a
/// given <c>(specHash, cx, cy)</c>, the manifest carries the extent and encoding
/// version, and the overview raster covers the whole chunk grid.
/// </summary>
public class MapChunkProtocolTests
{
    private static SimulationEngine NewEngine()
    {
        var engine = new SimulationEngine();
        engine.Initialize();
        return engine;
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Chunk_size_divides_the_product_world_cleanly()
    {
        var extent = MapOptions.Default.Width;
        Assert.Equal(0, extent % MapChunkProtocol.ChunkSize);
        Assert.Equal(extent / MapChunkProtocol.ChunkSize, MapChunkProtocol.ChunksPerSide(extent));
        Assert.Equal(4, MapChunkProtocol.ChunksPerSide(256));
        Assert.Equal(64, MapChunkProtocol.ChunkSize);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Chunk_transform_anchors_at_the_world_min_corner()
    {
        // Origin-centred world: the min corner is -16000, so chunk (0,0) starts
        // there — not at world tile (0,0).
        Assert.Equal((-16000, -15936), MapChunkProtocol.ChunkToTile(0, 1, -16000, -16000));
        Assert.Equal((15936, 15936), MapChunkProtocol.ChunkToTile(499, 499, -16000, -16000));
        Assert.Equal((0, 1), MapChunkProtocol.TileToChunk(-16000, -16000 + 64, -16000, -16000));
        // Floor division: the tile just left of the world min lands in chunk -1
        // (outside the grid), never in chunk 0.
        Assert.Equal((-1, 2), MapChunkProtocol.TileToChunk(-16000 - 1, -16000 + 128, -16000, -16000));
        Assert.Equal((0, 0), MapChunkProtocol.TileToChunk(-16000, -16000, -16000, -16000));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Chunk_bounds_are_clamped_to_the_world()
    {
        var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(499, 499, -16000, -16000, 15999, 15999);
        Assert.Equal((15936, 15936, 15999, 15999), (minX, minY, maxX, maxY));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Manifest_describes_extent_chunk_grid_and_encoding_version()
    {
        using var engine = NewEngine();
        var manifest = engine.BuildMapManifest();
        var options = engine.MapContext!.Options;
        var bounds = options.Bounds;

        Assert.True(manifest.HasMap);
        Assert.Equal(options.Width, manifest.Width);
        Assert.Equal(options.Height, manifest.Height);
        Assert.Equal(MapChunkProtocol.ChunkSize, manifest.ChunkSize);
        Assert.Equal(MapChunkProtocol.TileEncodingVersion, manifest.TileEncodingVersion);
        Assert.Equal(MapChunkProtocol.ChunksPerSide(options.Width), manifest.ChunksPerSideX);
        Assert.Equal(MapChunkProtocol.ChunksPerSide(options.Height), manifest.ChunksPerSideY);
        Assert.Equal(bounds.MinX, manifest.MinX);
        Assert.Equal(bounds.MinY, manifest.MinY);
        Assert.Equal(bounds.MaxX, manifest.MaxX);
        Assert.Equal(bounds.MaxY, manifest.MaxY);
        Assert.Equal(engine.MapContext.Generated.CanonicalSignature, manifest.SpecHash);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Manifest_publishes_the_generators_land_use_palette()
    {
        using var engine = NewEngine();
        var manifest = engine.BuildMapManifest();

        var palette = manifest.Palette;
        Assert.NotNull(palette);
        Assert.Equal(MapPaletteSnapshot.Version, palette.Version);

        // The manifest carries the generator's OWN table, fill for fill — not a second copy.
        var all = LandUsePalette.All;
        Assert.Equal(all.Count, palette.FillCount);
        Assert.Equal(all.Count, palette.Fills.Count);

        for (var i = 0; i < all.Count; i++)
        {
            var fill = all[i];
            var wire = palette.Fills[i];
            Assert.Equal(i, wire.Index);
            Assert.Equal(fill.Family.ToString(), wire.Family);
            Assert.Equal(fill.Variant, wire.Variant);
            Assert.Equal(fill.Name, wire.Name);
            Assert.Equal(fill.Hex, wire.Hex);
            Assert.Equal(fill.Rgb, wire.Rgb);
        }

        // No colour cap: the shipped palette is the visual target's 49 fills, and nothing here
        // clamps growth — a larger table would ride through unchanged.
        Assert.Equal(49, palette.FillCount);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Manifest_serialises_the_palette_with_its_wire_names()
    {
        using var engine = NewEngine();
        var json = JsonSerializer.Serialize(
            engine.BuildMapManifest(),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        // The client binds these exact camelCase keys; a rename breaks it silently.
        Assert.Contains("\"palette\"", json);
        Assert.Contains("\"fillCount\":49", json);
        Assert.Contains("\"family\":\"Water\"", json);
        Assert.Contains("\"hex\":\"#17517a\"", json);
        Assert.Contains("\"rgb\":", json);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Manifest_still_carries_the_palette_before_a_world_exists()
    {
        // The client renders its own placeholder city before (or without) a world; it still needs
        // the generator's colours, so an empty manifest publishes the palette too.
        using var engine = new SimulationEngine();
        var manifest = engine.BuildMapManifest();
        Assert.False(manifest.HasMap);
        Assert.NotNull(manifest.Palette);
        Assert.Equal(49, manifest.Palette!.FillCount);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Manifest_publishes_the_zoom_tier_thresholds()
    {
        using var engine = NewEngine();
        var manifest = engine.BuildMapManifest();

        Assert.NotNull(manifest.ZoomTiers);
        Assert.Equal(MapChunkProtocol.TilesToBlocksPixelsPerTile, manifest.ZoomTiers.TilesToBlocksPixelsPerTile);
        Assert.Equal(MapChunkProtocol.BlocksToCartogramPixelsPerTile, manifest.ZoomTiers.BlocksToCartogramPixelsPerTile);
        // The tiers are ordered coarse-to-fine: the tile tier cannot start below the
        // cartogram hand-off, or the two boundaries would cross.
        Assert.True(manifest.ZoomTiers.TilesToBlocksPixelsPerTile >= manifest.ZoomTiers.BlocksToCartogramPixelsPerTile);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Manifest_serialises_the_zoom_tiers_with_their_wire_names()
    {
        using var engine = NewEngine();
        var json = JsonSerializer.Serialize(
            engine.BuildMapManifest(),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        // The clients read these exact camelCase keys; a rename breaks them silently.
        Assert.Contains("\"zoomTiers\"", json);
        Assert.Contains("\"tilesToBlocksPixelsPerTile\":6", json);
        Assert.Contains("\"blocksToCartogramPixelsPerTile\":6", json);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Manifest_reports_no_map_before_generation()
    {
        using var engine = new SimulationEngine();
        var manifest = engine.BuildMapManifest();
        Assert.False(manifest.HasMap);
        Assert.Null(engine.BuildMapChunks(0, 0, 0, 0));
        Assert.Null(engine.BuildMapOverview());
        Assert.Null(engine.BuildMapLandUse());
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Chunk_runs_cover_the_chunk_exactly_and_match_the_layout()
    {
        using var engine = NewEngine();
        var layout = engine.MapContext!.Map.Layout!;
        var bounds = engine.MapContext.Options.Bounds;

        var batch = engine.BuildMapChunks(0, 0, 0, 0)!;
        var chunk = Assert.Single(batch.Chunks);
        Assert.Equal(0, chunk.Cx);
        Assert.Equal(0, chunk.Cy);

        var flags = new Dictionary<(int X, int Y), string>();
        foreach (var run in chunk.Tiles)
        {
            Assert.InRange(run.Length, 1, MapChunkProtocol.ChunkSize);
            Assert.InRange(run.X, 0, MapChunkProtocol.ChunkSize - 1);
            Assert.InRange(run.Y, 0, MapChunkProtocol.ChunkSize - 1);
            for (var offset = 0; offset < run.Length; offset++)
                flags[(run.X + offset, run.Y)] = run.Flags;
        }

        Assert.Equal(
            MapChunkProtocol.ChunkSize * MapChunkProtocol.ChunkSize,
            chunk.Tiles.Sum(run => run.Length));

        for (var y = 0; y < MapChunkProtocol.ChunkSize; y++)
        {
            for (var x = 0; x < MapChunkProtocol.ChunkSize; x++)
            {
                Assert.True(flags.TryGetValue((x, y), out var actual), $"Missing tile {x},{y}");
                Assert.Equal(layout.FlagsAt(new TileCoord(bounds.MinX + x, bounds.MinY + y)).ToString(), actual);
            }
        }
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_multi_chunk_batch_contains_one_entry_per_address()
    {
        using var engine = NewEngine();
        var batch = engine.BuildMapChunks(1, 1, 2, 2)!;
        Assert.Equal(4, batch.Chunks.Count);
        Assert.Equal(
            4,
            batch.Chunks.Select(chunk => (chunk.Cx, chunk.Cy)).Distinct().Count());
        Assert.Contains(batch.Chunks, chunk => chunk.Cx == 1 && chunk.Cy == 1);
        Assert.Contains(batch.Chunks, chunk => chunk.Cx == 2 && chunk.Cy == 2);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Chunk_payload_is_byte_stable_for_a_spec_and_address()
    {
        using var engine = NewEngine();
        var first = JsonSerializer.Serialize(engine.BuildMapChunks(1, 1, 2, 2));
        var second = JsonSerializer.Serialize(engine.BuildMapChunks(1, 1, 2, 2));
        Assert.Equal(first, second);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Out_of_range_chunk_address_is_rejected()
    {
        using var engine = NewEngine();
        var manifest = engine.BuildMapManifest();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            engine.BuildMapChunks(0, 0, manifest.ChunksPerSideX, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            engine.BuildMapChunks(0, 0, 0, manifest.ChunksPerSideY));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            engine.BuildMapChunks(-1, 0, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            engine.BuildMapChunks(1, 0, 0, 0));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Chunk_batch_scopes_tiles_and_buildings_to_one_rect()
    {
        using var engine = NewEngine();
        var world = engine.World!;
        var map = engine.MapContext!;
        HousingBootstrap.CreateStock(world, engine.Economy!, 0, map: map);

        var batch = engine.BuildMapChunks(1, 1, 1, 1)!;
        var rect = new MapBounds(batch.MinX, batch.MinY, batch.MaxX, batch.MaxY);
        Assert.Equal(map.Options.Bounds.MinX + MapChunkProtocol.ChunkSize, batch.MinX);

        var intersecting = map.Map.Placements.Values
            .Where(placement => placement.Bounds.Intersects(rect))
            .ToList();

        Assert.Equal(intersecting.Count, batch.Buildings.Count);
        foreach (var building in batch.Buildings)
        {
            var footprint = new MapBounds(
                building.X, building.Y,
                building.X + building.Width - 1, building.Y + building.Height - 1);
            Assert.True(footprint.Intersects(rect), $"Building {building.NetworkId} is outside the requested rect.");
        }
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Overview_raster_covers_every_chunk_and_carries_the_manifest_spec()
    {
        using var engine = NewEngine();
        var manifest = engine.BuildMapManifest();
        var overview = engine.BuildMapOverview()!;

        Assert.Equal(manifest.SpecHash, overview.SpecHash);
        Assert.Equal(manifest.ChunksPerSideX, overview.Columns);
        Assert.Equal(manifest.ChunksPerSideY, overview.Rows);
        Assert.Equal(MapChunkProtocol.ChunkSize, overview.ChunkSize);
        Assert.Equal(MapChunkProtocol.OverviewEncodingVersion, overview.OverviewEncodingVersion);

        var cells = new Dictionary<(int Cx, int Cy), string>();
        foreach (var run in overview.Cells)
        {
            Assert.InRange(run.Length, 1, overview.Columns);
            for (var offset = 0; offset < run.Length; offset++)
                cells[(run.Start + offset, run.Row)] = run.Class;
        }

        Assert.Equal(overview.Columns * overview.Rows, cells.Count);
        foreach (var cellClass in cells.Values)
            Assert.Contains(cellClass, new[] { "None", "Wild", "Sparse", "Settled", "Dense" });
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Overview_is_stable_across_calls()
    {
        using var engine = NewEngine();
        var first = JsonSerializer.Serialize(engine.BuildMapOverview());
        var second = JsonSerializer.Serialize(engine.BuildMapOverview());
        Assert.Equal(first, second);
    }

    /// <summary>
    /// Every cell's published class must equal the quantised built fraction of its chunk -
    /// the property the old dominant-terrain raster could not hold, because at the
    /// generator's densities roads are ~3.5% of tiles and can never dominate a 4096-tile cell.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Overview_class_matches_the_built_fraction_of_each_chunk()
    {
        using var engine = NewEngine();
        var layout = engine.MapContext!.Map.Layout!;
        var bounds = engine.MapContext.Options.Bounds;
        var overview = engine.BuildMapOverview()!;

        var cells = new Dictionary<(int Cx, int Cy), string>();
        foreach (var run in overview.Cells)
            for (var offset = 0; offset < run.Length; offset++)
                cells[(run.Start + offset, run.Row)] = run.Class;

        for (var cy = 0; cy < overview.Rows; cy++)
        {
            for (var cx = 0; cx < overview.Columns; cx++)
            {
                var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(
                    cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);
                var rect = new MapBounds(minX, minY, maxX, maxY);

                var expected = ChunkTerrain.Classify(ChunkTerrain.BuiltTiles(layout, rect), rect.Area);
                Assert.Equal(expected, cells[(cx, cy)]);
            }
        }
    }

    /// <summary>
    /// The regression this card exists for: a whole-world overview must contain more than
    /// one run per row and cells that are not empty country, so the far zoom carries
    /// information instead of one flat rectangle.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Overview_carries_structure_not_one_run_per_row()
    {
        using var engine = NewEngine();
        var overview = engine.BuildMapOverview()!;

        Assert.True(overview.Cells.Count > overview.Rows,
            $"expected more than one run per row, got {overview.Cells.Count} runs for {overview.Rows} rows");

        var nonWild = overview.Cells.Where(r => r.Class != "Wild").Sum(r => (long)r.Length);
        Assert.True(nonWild > 0, "the whole overview collapsed to empty country");
    }

    // ── the land-use raster (whole-world ground colour) ──────────────────────

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void LandUse_raster_covers_every_cell_at_16_tiles_per_pixel_and_carries_the_manifest_spec_and_version()
    {
        using var engine = NewEngine();
        var manifest = engine.BuildMapManifest();
        var landUse = engine.BuildMapLandUse()!;

        Assert.Equal(manifest.SpecHash, landUse.SpecHash);
        Assert.Equal(MapChunkProtocol.LandUseEncodingVersion, landUse.LandUseEncodingVersion);
        Assert.Equal(MapChunkProtocol.ChunkSize, landUse.ChunkSize);

        // The raster pitch is the SERVER's and is published; it is NOT the chunk size any more.
        Assert.Equal(MapChunkProtocol.LandUseTilesPerPixel, landUse.TilesPerPixel);
        Assert.Equal(MapChunkProtocol.LandUseCellsPerSide(manifest.Width), landUse.Columns);
        Assert.Equal(MapChunkProtocol.LandUseCellsPerSide(manifest.Height), landUse.Rows);
        Assert.Equal(
            manifest.ChunksPerSideX * (MapChunkProtocol.ChunkSize / MapChunkProtocol.LandUseTilesPerPixel),
            landUse.Columns);

        var grid = DecodeLandUseRuns(landUse);

        // Every fill is a valid index into the manifest's OWN palette table.
        var fillCount = manifest.Palette!.FillCount;
        foreach (var fill in grid)
            Assert.InRange(fill, 0, fillCount - 1);
    }

    /// <summary>
    /// Every cell's published fill must be the generator's own palette fill for its RASTER cell's
    /// centre tile (16 tiles per cell, offset +8) — recomputed here independently through
    /// <see cref="LandUsePalette.FillAt"/> + <see cref="LandUsePalette.IndexOf"/>, so a client that
    /// resolves the index against the manifest palette paints exactly the generator's ground, with
    /// the cell-scale edge warp intact.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void LandUse_fill_matches_the_generators_palette_at_the_cell_centre()
    {
        using var engine = NewEngine();
        var layout = engine.MapContext!.Map.Layout!;
        var bounds = engine.MapContext.Options.Bounds;
        var field = layout.LandUse!;
        var landUse = engine.BuildMapLandUse()!;

        var grid = DecodeLandUseRuns(landUse);
        var pitch = landUse.TilesPerPixel;

        for (var cy = 0; cy < landUse.Rows; cy++)
        {
            for (var cx = 0; cx < landUse.Columns; cx++)
            {
                var centreX = Math.Min(bounds.MinX + cx * pitch + pitch / 2, bounds.MaxX);
                var centreY = Math.Min(bounds.MinY + cy * pitch + pitch / 2, bounds.MaxY);

                var expected = LandUsePalette.IndexOf(LandUsePalette.FillAt(
                    field.Seed,
                    centreX,
                    centreY,
                    field.ZoneAt(centreX, centreY),
                    field.NaturalCoverAt(centreX, centreY),
                    field.MaterialAt(centreX, centreY)));

                Assert.Equal(expected, grid[cy * landUse.Columns + cx]);
            }
        }
    }

    /// <summary>
    /// The ground is a land-use raster, not one flat colour: it carries more than one fill and
    /// breaks into more than one run per row. (Richness at the product extent — tens of fills
    /// across the palette — is measured by the harness <c>tools/measure-t_ec774323</c>, which
    /// drives the 16000² world this suite's 256² scaffold cannot represent.)
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void LandUse_carries_palette_variety_not_one_flat_colour()
    {
        using var engine = NewEngine();
        var landUse = engine.BuildMapLandUse()!;

        var runs = landUse.Runs.Count / 2;
        var distinct = landUse.Runs.Where((_, i) => i % 2 == 1).Distinct().Count();
        Assert.True(distinct >= 2,
            $"the whole-world ground collapsed to one flat colour ({distinct} distinct fill)");

        // More than one run per row — the ground is not one flat colour per row.
        Assert.True(runs > landUse.Rows,
            $"expected more than one run per row, got {runs} runs for {landUse.Rows} rows");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void LandUse_is_stable_across_calls()
    {
        using var engine = NewEngine();
        var first = JsonSerializer.Serialize(engine.BuildMapLandUse());
        var second = JsonSerializer.Serialize(engine.BuildMapLandUse());
        Assert.Equal(first, second);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void LandUse_serialises_with_its_wire_names()
    {
        using var engine = NewEngine();
        var json = JsonSerializer.Serialize(
            engine.BuildMapLandUse(),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        // The client binds these exact camelCase keys; a rename breaks it silently.
        Assert.Contains("\"landUseEncodingVersion\":", json);
        Assert.Contains("\"tilesPerPixel\":", json);
        Assert.Contains("\"runs\":", json);
        Assert.DoesNotContain("\"cells\":", json);
        Assert.Contains($"\"landUseEncodingVersion\":{MapChunkProtocol.LandUseEncodingVersion}", json);
        Assert.Contains($"\"tilesPerPixel\":{MapChunkProtocol.LandUseTilesPerPixel}", json);
    }

    /// <summary>
    /// Decode the wire RLE (<c>runs</c> = row-major <c>(length, fill)</c> integer pairs) into a
    /// dense row-major grid, asserting every structural rule a client also relies on: pairs, no
    /// empty run, no run crossing a row, and complete coverage of <c>Columns × Rows</c>.
    /// </summary>
    private static int[] DecodeLandUseRuns(MapLandUse landUse)
    {
        Assert.Equal(0, landUse.Runs.Count % 2);

        var grid = new int[landUse.Columns * landUse.Rows];
        var cursor = 0;
        for (var i = 0; i < landUse.Runs.Count; i += 2)
        {
            var length = landUse.Runs[i];
            var fill = landUse.Runs[i + 1];

            Assert.InRange(length, 1, landUse.Columns);
            Assert.True(cursor + length <= grid.Length,
                $"run at index {i} overruns the raster ({cursor} + {length} > {grid.Length})");
            Assert.True(cursor / landUse.Columns == (cursor + length - 1) / landUse.Columns,
                $"run at index {i} crosses a row boundary");

            for (var offset = 0; offset < length; offset++)
                grid[cursor + offset] = fill;
            cursor += length;
        }

        Assert.Equal(grid.Length, cursor);
        return grid;
    }
}
