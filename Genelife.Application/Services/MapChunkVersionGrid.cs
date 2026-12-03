using Genelife.Api.DTOs;
using Genelife.Map.Store;

namespace Genelife.Api.Services;

/// <summary>
/// Builds the <c>GET /api/map/chunks/versions</c> payload for one chunk rectangle — the wire half
/// of the per-chunk revisions <see cref="ChunkStore"/> already keeps (P1, <c>e11beb2</c>).
///
/// <para>
/// <b>Two shapes, one call.</b> With <c>since</c> omitted or 0 the answer is the <b>dense</b> grid:
/// one row of revisions per chunk row, in the client's own row-major order, so a cold client can
/// seed its cache keyed on <c>(specHash, revision)</c> in one round trip. With <c>since = R</c> the
/// answer is a <b>diff</b>: exactly the chunks whose revision is greater than <c>R</c>, or
/// <c>unchanged = true</c> when none are. <c>now</c> is the world's current global edit revision —
/// the value the client stores and sends back as the next <c>since</c>.
/// </para>
///
/// <para>
/// <b>Cost is O(chunks in range) and it never touches a tile.</b> The builder reads one int per
/// chunk from the store's revision array (<see cref="ChunkStore.TryGetRevision"/>); it does not
/// materialise a chunk, does not run the generator and does not look at buildings. That is what
/// makes the <c>unchanged</c> answer cheap enough to poll on every viewport tick. The aggregate
/// hierarchy the first design proposed (a max-revision tree over the chunk grid) is deliberately
/// NOT built: a viewport-sized poll is a few hundred int reads, and the tree only pays off for a
/// far-zoom request over a hundred thousand chunks — a case to add on a measurement, not in advance.
/// </para>
///
/// <para>
/// <b>2D only.</b> Floors are a building property, not a map axis, so there is no <c>z</c> here and
/// no volumetric addressing: the grid is the same <c>(cx, cy)</c> grid every other chunk endpoint uses.
/// </para>
/// </summary>
public static class MapChunkVersionGrid
{
    /// <summary>
    /// The versions payload for the inclusive chunk rectangle <c>(x0,y0)..(x1,y1)</c>.
    ///
    /// <paramref name="store"/> is <c>null</c> for a world restored from bytes (which carries no
    /// chunk store yet): every revision then reads 0 and <c>now</c> is 0, which is the honest
    /// "nothing has been edited" answer rather than a 409 — the client caches on
    /// <c>(specHash, revision)</c> and a store-less world is simply never revised.
    /// </summary>
    /// <param name="since">
    /// The client's last seen <c>now</c>. Omitted or 0 asks for the dense grid; a positive value asks
    /// for the deltas only. Revisions are assigned from one monotonic global counter, so
    /// <c>revision &gt; since</c> is exactly "this chunk changed after the client's snapshot".
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">The rectangle is inverted or not a valid address range.</exception>
    public static MapChunkVersions Build(
        ChunkStore? store,
        string specHash,
        int layoutVersion,
        int x0,
        int y0,
        int x1,
        int y1,
        int? since)
    {
        if (x1 < x0 || y1 < y0)
            throw new ArgumentOutOfRangeException(nameof(x0), $"Chunk range ({x0},{y0})..({x1},{y1}) is inverted.");

        var result = new MapChunkVersions
        {
            SpecHash = specHash,
            LayoutVersion = layoutVersion,
            Now = store?.EditRevision ?? 0,
            X0 = x0,
            Y0 = y0,
            X1 = x1,
            Y1 = y1
        };

        // A cold client (no `since`, or the revision it has is 0 = "never edited") asks for the grid.
        if (since is null || since.Value <= 0)
        {
            result.Grid = new List<List<int>>(y1 - y0 + 1);
            for (var cy = y0; cy <= y1; cy++)
            {
                var row = new List<int>(x1 - x0 + 1);
                for (var cx = x0; cx <= x1; cx++)
                    row.Add(RevisionAt(store, cx, cy));
                result.Grid.Add(row);
            }

            return result;
        }

        var changed = new List<int[]>();
        for (var cy = y0; cy <= y1; cy++)
        {
            for (var cx = x0; cx <= x1; cx++)
            {
                var revision = RevisionAt(store, cx, cy);
                if (revision > since.Value)
                    changed.Add([cx, cy, revision]);
            }
        }

        if (changed.Count == 0)
            result.Unchanged = true;
        else
            result.Changed = changed;

        return result;
    }

    private static int RevisionAt(ChunkStore? store, int cx, int cy) =>
        store is not null && store.TryGetRevision(new ChunkKey(cx, cy), out var revision) ? revision : 0;
}
