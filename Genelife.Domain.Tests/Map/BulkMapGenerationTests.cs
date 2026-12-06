using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Store;

namespace Genelife.UnitTests.Map;

/// <summary>
/// Guards the shape ticket 0006 establishes
/// (<c>docs/tickets/0006-bulk-map-generation-at-creation.md</c>): the world's tiles are one dense
/// plane produced by ONE banded run of the pass pipeline at creation, a read never re-invokes the
/// pipeline, and a terrain edit patches that plane in place.
///
/// <para>
/// Deliberately <b>not</b> tested here: that the bulk output equals the old per-chunk output. The
/// owner cut that whole-map digest-equality gate on purpose — a tile difference is found by hand,
/// not by a test — so this file pins the read shape, not the tile bytes.
/// </para>
/// </summary>
public class BulkMapGenerationTests
{
    /// <summary>A non-square, non-product extent: the bands and the row arithmetic must not care.</summary>
    private const int Width = 1024;

    private const int Height = 768;

    private const int BandTiles = 128;

    private sealed record World(TileFlags[] Plane, PassPipeline Pipeline, MapBounds Bounds);

    private static readonly Lazy<World> Shared = new(Create);

    private static World Create()
    {
        var options = new MapOptions { Width = Width, Height = Height, Seed = 7 };
        var generation = MapGenerationOptions.Default;
        var context = PassContext.ForProductWorld(
            options,
            generation,
            MapGenerator.ResolveTerrainOptions(options));

        var pipeline = MapGenerator.CreatePipeline();
        var plane = BulkTileGenerator.Generate(pipeline, context, bandTiles: BandTiles);
        return new World(plane, pipeline, options.Bounds);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Creation_runs_the_pipeline_once_per_band_and_a_read_never_runs_it_again()
    {
        var world = Shared.Value;

        Assert.Equal(world.Bounds.Area, world.Plane.Length);
        Assert.Equal(BulkTileGenerator.BandCount(Height, BandTiles), world.Pipeline.Executions);

        // The world the generator builds: the plane, the grid over it, the store over the same array.
        var grid = TileGrid.FromArray(world.Plane, world.Bounds);
        var store = new ChunkStore(world.Bounds, world.Plane);

        // Reading tiles and materialising chunks is all the plane — no pass may run for any of it.
        for (var i = 0; i < 1_000; i++)
            _ = grid[new TileCoord(world.Bounds.MinX + (i * 3), world.Bounds.MinY + i)];

        _ = store.Materialise(new ChunkKey(0, 0));
        _ = store.Materialise(new ChunkKey(3, 5));
        _ = store.TileAt(0, 0);

        Assert.Equal(BulkTileGenerator.BandCount(Height, BandTiles), world.Pipeline.Executions);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_terrain_edit_patches_the_plane_the_grid_reads()
    {
        var world = Shared.Value;
        var grid = TileGrid.FromArray(world.Plane, world.Bounds);
        var store = new ChunkStore(world.Bounds, world.Plane);

        var tile = new TileCoord(world.Bounds.MinX + 30, world.Bounds.MinY + 40);
        var before = grid[tile];
        var after = (before & TileFlags.Water) != 0 ? TileFlags.Land : TileFlags.Water;

        store.Write(tile, after, autoCompact: false);

        // The grid, the store and the plane are the same ground: one write, visible everywhere,
        // with no cache to invalidate (TileGrid.InvalidateChunk is a no-op now).
        Assert.Equal(after, grid[tile]);
        Assert.Equal(after, store.TileAt(tile.X, tile.Y));
        Assert.Equal(after, world.Plane[((tile.Y - world.Bounds.MinY) * world.Bounds.Width) + (tile.X - world.Bounds.MinX)]);

        var chunk = store.ChunkOf(tile);
        var chunkBounds = store.BoundsOf(chunk);
        var materialised = store.Materialise(chunk);
        var localIndex = ((tile.Y - chunkBounds.MinY) * chunkBounds.Width) + (tile.X - chunkBounds.MinX);
        Assert.Equal(after, materialised[localIndex]);
    }
}
