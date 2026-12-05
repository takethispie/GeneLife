using Genelife.Map;

namespace Genelife.UnitTests.Map;

/// <summary>
/// Guards the startup prime (<see cref="TileGrid.PrimeAll"/>) against the only thing it promises: after
/// it finishes, every chunk of the world is in <b>the cache the request path reads</b>, and reading a tile
/// therefore never runs the chunk renderer again. Also guards the two props that make the prime usable at
/// world scale — it resumes across slices, and it leaves an already-cached/materialised grid alone.
/// </summary>
public class TileGridPrimeTests
{
    /// <summary>A renderer that counts its calls, so "cached" is observable as "the renderer did not run".</summary>
    private sealed class CountingRenderer
    {
        public int Calls { get; private set; }
        public List<MapBounds> Rendered { get; } = new();

        public TileFlags[] Render(MapBounds chunk)
        {
            Calls++;
            Rendered.Add(chunk);
            var flags = new TileFlags[chunk.Width * chunk.Height];
            for (var i = 0; i < flags.Length; i++)
            {
                // A value that depends on the tile's world coordinate, so a wrong chunk origin or a
                // swapped row/column shows up as a mismatched tile rather than passing by luck.
                var x = chunk.MinX + i % chunk.Width;
                var y = chunk.MinY + i / chunk.Width;
                flags[i] = (x + y) % 7 == 0 ? TileFlags.Road : TileFlags.Land;
            }

            return flags;
        }
    }

    private static MapBounds Bounds(int width, int height) =>
        new MapOptions { MapId = "w", Version = 1, Seed = 3, Width = width, Height = height }.Bounds;

    [Theory]
    [InlineData(256, 256)]   // 4x4 whole chunks
    [InlineData(200, 130)]   // 4x3 chunks, clipped edge chunks (8 and 2 tiles)
    [InlineData(64, 64)]     // one chunk exactly
    public void Prime_renders_every_chunk_once_into_the_cache_the_indexer_reads(int width, int height)
    {
        var bounds = Bounds(width, height);
        var renderer = new CountingRenderer();
        var primed = TileGrid.FromChunkRenderer(bounds, 64, renderer.Render);
        // The same world, read the way a request reads it: cold, chunk by chunk, on demand.
        var cold = TileGrid.FromChunkRenderer(bounds, 64, new CountingRenderer().Render);

        var step = primed.PrimeAll(int.MaxValue);

        var expectedChunks = primed.ChunksPerSideX * primed.ChunksPerSideY;
        Assert.Equal(expectedChunks, step.TotalChunks);
        Assert.Equal(expectedChunks, step.Primed);
        Assert.Equal(expectedChunks, step.PrimedTotal);
        Assert.True(step.Complete);
        Assert.Equal(expectedChunks, primed.CachedChunks);
        Assert.Equal(expectedChunks, renderer.Calls);

        // Reading every tile of the world after the prime must not run the renderer again: this is the
        // request path (ChunkTile -> the same chunkRenderer) hitting the cache the prime filled.
        var callsAfterPrime = renderer.Calls;
        for (var y = bounds.MinY; y <= bounds.MaxY; y++)
        {
            for (var x = bounds.MinX; x <= bounds.MaxX; x++)
            {
                var tile = new TileCoord(x, y);
                Assert.Equal(cold[tile], primed[tile]);
            }
        }

        Assert.Equal(callsAfterPrime, renderer.Calls);
    }

    [Fact]
    public void Prime_resumes_across_slices_and_only_completes_on_the_last_one()
    {
        var bounds = Bounds(320, 192); // 5x3 = 15 chunks
        var renderer = new CountingRenderer();
        var grid = TileGrid.FromChunkRenderer(bounds, 64, renderer.Render);

        var steps = new List<TilePrimeStep>();
        while (true)
        {
            var step = grid.PrimeAll(2);
            steps.Add(step);
            if (step.Complete)
                break;
        }

        Assert.Equal(8, steps.Count);
        Assert.Equal(new[] { 2, 4, 6, 8, 10, 12, 14, 15 }, steps.Select(s => s.PrimedTotal).ToArray());
        Assert.Equal(15, steps[^1].TotalChunks);
        Assert.True(steps.Take(steps.Count - 1).All(s => !s.Complete));
        Assert.Equal(15, renderer.Calls);
        Assert.Equal(15, grid.CachedChunks);
        // A finished prime is inert: no re-render, no progress to report.
        var again = grid.PrimeAll(4);
        Assert.True(again.Complete);
        Assert.Equal(0, again.Primed);
        Assert.Equal(15, renderer.Calls);
    }

    [Fact]
    public void Prime_walks_chunks_row_major_from_the_world_min_corner()
    {
        var bounds = Bounds(200, 130);
        var renderer = new CountingRenderer();
        var grid = TileGrid.FromChunkRenderer(bounds, 64, renderer.Render);

        grid.PrimeAll(int.MaxValue);

        var expected = new List<MapBounds>
        {
            new(-100, -65, -37, -2), new(-36, -65, 27, -2), new(28, -65, 91, -2), new(92, -65, 99, -2),
            new(-100, -1, -37, 62), new(-36, -1, 27, 62), new(28, -1, 91, 62), new(92, -1, 99, 62),
            new(-100, 63, -37, 64), new(-36, 63, 27, 64), new(28, 63, 91, 64), new(92, 63, 99, 64)
        };
        Assert.Equal(expected, renderer.Rendered);
    }

    [Fact]
    public void Prime_is_a_no_op_when_the_grid_has_no_chunk_renderer()
    {
        var bounds = Bounds(128, 128);
        var materialised = TileGrid.FromArray(new TileFlags[bounds.Area], bounds);
        var lazy = TileGrid.Lazy(bounds, _ => TileFlags.Land);

        foreach (var grid in new[] { materialised, lazy })
        {
            var step = grid.PrimeAll(8);
            Assert.True(step.Complete);
            Assert.Equal(0, step.TotalChunks);
            Assert.Equal(0, step.PrimedTotal);
            Assert.Equal(0, grid.ChunksPerSideX);
        }
    }

    [Fact]
    public void Invalidating_the_cache_restarts_the_prime()
    {
        var bounds = Bounds(128, 128); // 2x2
        var renderer = new CountingRenderer();
        var grid = TileGrid.FromChunkRenderer(bounds, 64, renderer.Render);

        grid.PrimeAll(1);
        Assert.Equal(1, grid.CachedChunks);
        Assert.Equal(1, grid.InvalidateAll());
        Assert.Equal(0, grid.CachedChunks);

        var step = grid.PrimeAll(int.MaxValue);
        Assert.Equal(4, step.PrimedTotal);
        Assert.True(step.Complete);
        Assert.Equal(4, grid.CachedChunks);
        Assert.Equal(5, renderer.Calls); // 1 before the invalidate, 4 after
    }
}
