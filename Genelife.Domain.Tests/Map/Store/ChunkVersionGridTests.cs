using System.Text.Json;
using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Genelife.Map;
using Genelife.Map.Store;

namespace Genelife.UnitTests.Map.Store;

/// <summary>
/// The wire half of the per-chunk revisions (<c>GET /api/map/chunks/versions</c>): the dense grid for
/// a cold client and the <c>since</c> diff for one that already holds a revision.
///
/// <para>
/// The store's counters are P1's (<c>e11beb2</c>) and are tested in <see cref="ChunkStoreTests"/>;
/// what is pinned here is that the payload reads them correctly — one write moves exactly one chunk,
/// the diff names exactly that chunk, an unchanged range says so and carries no grid, and the dense
/// grid stays inside its byte budget.
/// </para>
/// </summary>
public class ChunkVersionGridTests
{
    private const int Width = 1024;
    private const int Height = 640;
    private const string SpecHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static readonly MapBounds Bounds = new(-Width / 2, -Height / 2, Width / 2 - 1, Height / 2 - 1);

    private static TileFlags[] BaseChunk(MapBounds chunk)
    {
        var tiles = new TileFlags[chunk.Area];
        Array.Fill(tiles, TileFlags.Land);
        return tiles;
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Dense_grid_is_row_major_and_zero_for_a_fresh_world()
    {
        var store = new ChunkStore(Bounds, BaseChunk);

        var versions = MapChunkVersionGrid.Build(store, SpecHash, layoutVersion: 1, 0, 0, 2, 1, since: null);

        Assert.Equal(SpecHash, versions.SpecHash);
        Assert.Equal(1, versions.LayoutVersion);
        Assert.Equal(0, versions.Now);
        Assert.False(versions.Unchanged);
        Assert.Null(versions.Changed);

        // Rows are y0..y1 (outer), entries x0..x1 (inner) — the client's own row-major order.
        Assert.NotNull(versions.Grid);
        Assert.Equal(2, versions.Grid!.Count);
        Assert.All(versions.Grid, row => Assert.Equal(3, row.Count));
        Assert.All(versions.Grid, row => Assert.All(row, revision => Assert.Equal(0, revision)));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_explicit_zero_since_asks_for_the_dense_grid()
    {
        var store = new ChunkStore(Bounds, BaseChunk);
        store.Write(new TileCoord(0, 0), TileFlags.Land | TileFlags.Occupied);

        var versions = MapChunkVersionGrid.Build(store, SpecHash, 1, 0, 0, 1, 1, since: 0);

        // `since = 0` means "I have never seen an edit" — the seed response, not a diff.
        Assert.NotNull(versions.Grid);
        Assert.Null(versions.Changed);
        Assert.False(versions.Unchanged);
        Assert.Equal(1, versions.Now);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void One_write_moves_exactly_one_chunk_and_the_diff_names_it()
    {
        var store = new ChunkStore(Bounds, BaseChunk);

        // Some history first, so the client's `since` is a real non-zero revision.
        store.Write(new TileCoord(Bounds.MinX, Bounds.MinY), TileFlags.Land | TileFlags.Occupied);
        store.Write(new TileCoord(Bounds.MinX + 1, Bounds.MinY), TileFlags.Land | TileFlags.Occupied);
        store.Write(new TileCoord(Bounds.MinX + 2, Bounds.MinY), TileFlags.Land | TileFlags.Occupied);

        var before = MapChunkVersionGrid.Build(store, SpecHash, 1, 0, 0, 3, 3, since: null);
        Assert.Equal(3, before.Now);

        // One synthetic edit — the stand-in for a building placement until P3's command layer routes
        // placement through the store (there is no production Write caller yet).
        var target = new TileCoord(Bounds.MinX + 3 * ChunkStore.ChunkSize, Bounds.MinY + 2 * ChunkStore.ChunkSize);
        store.Write(target, TileFlags.Land | TileFlags.Occupied);
        var edited = store.ChunkOf(target);

        var diff = MapChunkVersionGrid.Build(store, SpecHash, 1, 0, 0, 3, 3, since: before.Now);

        Assert.False(diff.Unchanged);
        Assert.Null(diff.Grid);
        Assert.NotNull(diff.Changed);
        var entry = Assert.Single(diff.Changed!);
        Assert.Equal(new[] { edited.Cx, edited.Cy, 4 }, entry);
        Assert.Equal(4, diff.Now);

        // Exactly one chunk was touched: every other address in the range still reads its old revision.
        for (var cy = 0; cy <= 3; cy++)
        {
            for (var cx = 0; cx <= 3; cx++)
            {
                var expected = (cx, cy) switch
                {
                    (0, 0) => 3, // the three first writes all landed in chunk (0,0)
                    (3, 2) => 4, // the synthetic edit
                    _ => 0
                };
                Assert.Equal(expected, store.RevisionOf(new ChunkKey(cx, cy)));
            }
        }

        // And re-polling at the NEW revision is the cheap `unchanged` answer.
        var idle = MapChunkVersionGrid.Build(store, SpecHash, 1, 0, 0, 3, 3, since: diff.Now);
        Assert.True(idle.Unchanged);
        Assert.Null(idle.Grid);
        Assert.Null(idle.Changed);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_15x10_dense_grid_stays_under_a_kilobyte_of_json()
    {
        var store = new ChunkStore(Bounds, BaseChunk);
        store.Write(new TileCoord(0, 0), TileFlags.Land | TileFlags.Occupied);

        var versions = MapChunkVersionGrid.Build(store, SpecHash, 1, 0, 0, 14, 9, since: null);
        Assert.Equal(10, versions.Grid!.Count);
        Assert.Equal(15, versions.Grid[0].Count);

        var json = JsonSerializer.Serialize(
            versions,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        Assert.True(json.Length <= 1024, $"a 15x10 dense grid costs {json.Length} B: {json}");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_world_without_a_chunk_store_reports_zero_revisions_rather_than_failing()
    {
        // A world restored from bytes has no store yet (P4's business); the honest answer is
        // "nothing has been edited", not a 409 that would strand the client's cache.
        var versions = MapChunkVersionGrid.Build(store: null, SpecHash, 2, 0, 0, 1, 1, since: null);

        Assert.Equal(0, versions.Now);
        Assert.All(versions.Grid!, row => Assert.All(row, revision => Assert.Equal(0, revision)));

        var diff = MapChunkVersionGrid.Build(store: null, SpecHash, 2, 0, 0, 1, 1, since: 5);
        Assert.True(diff.Unchanged);
        Assert.Null(diff.Changed);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_inverted_range_is_rejected()
    {
        var store = new ChunkStore(Bounds, BaseChunk);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => MapChunkVersionGrid.Build(store, SpecHash, 1, 2, 2, 1, 1, since: null));
    }
}
