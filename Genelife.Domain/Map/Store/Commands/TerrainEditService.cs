namespace Genelife.Map.Store.Commands;

/// <summary>
/// The world's <b>occupancy layer</b> (Layer A), as the command layer needs it: "is any tile in this
/// rectangle already owned by a building footprint?".
///
/// <para>
/// <see cref="WorldMap"/> implements it over its sparse placement index. The interface exists so the
/// command layer does not depend on the whole map aggregate — a test can answer from a handful of
/// tiles, and the service stays in <c>Genelife.Domain</c> with no engine state.
/// </para>
/// </summary>
public interface IOccupancyLayer
{
    /// <summary>
    /// The first occupied tile inside <paramref name="rect"/>, if any. The tile is the offending one
    /// the refusal names.
    /// </summary>
    bool TryFindOccupiedTile(MapBounds rect, out TileCoord tile);
}

/// <summary>
/// The <b>one path</b> by which the world's ground changes after generation — the P3 command layer of
/// <c>docs/plans/worldgen-rewrite/README.md</c> §4, designed in
/// <c>docs/research/grid-map-mutation.md</c> §5 and §8.
///
/// <para>
/// <b>Validate first, then append — never both.</b> Every check runs before the first
/// <see cref="ChunkStore.Write"/>, in this order, and a failed check returns a
/// <see cref="TerrainEditRefusal"/> with <b>no</b> side effect:
/// </para>
/// <list type="number">
/// <item><description><b>Bounds</b> — the rectangle is wholly inside <see cref="ChunkStore.Bounds"/>.
/// Out-of-world tiles are silent on the read path (<see cref="ChunkStore.TileAt"/> returns
/// <see cref="TileFlags.None"/>); a <i>write</i> to one is refused, not clipped, because clipping would
/// silently move an edit.</description></item>
/// <item><description><b>Ground cover only</b> — <see cref="TileFlags"/> values carrying the water bit
/// (world-owned water level) or an overlay bit (<c>Occupied</c>/<c>Reserved</c>) are refused by name
/// (PO ruling 2026-12-03). Elevation is not a <see cref="TileFlags"/> value at all, so a command cannot
/// express it.</description></item>
/// <item><description><b>Not a building footprint</b> — the occupancy layer (Layer A) is asked whether
/// any tile of the rectangle is claimed; paving under a building is out of scope and refused explicitly
/// rather than silently allowed.</description></item>
/// <item><description><b>Area cap</b> — <see cref="MaxTilesPerCommand"/> (64×64 = one chunk) bounds how
/// much one command can queue, so no single request can order a world-scale repaint.</description></item>
/// </list>
///
/// <para>
/// <b>Only the changed tiles are appended.</b> The service materialises each covered chunk once, compares
/// the rectangle's tiles with the requested value, and writes only the differing ones — so a repaint of a
/// value already in place is an accepted no-op that moves no revision. The intent
/// (<see cref="TerrainEditCommand.Intent"/>) rides every appended delta.
/// </para>
///
/// <para>
/// <b>Not thread-safe</b>, like the store: it runs under the engine's world write lock.
/// </para>
/// </summary>
public sealed class TerrainEditService
{
    /// <summary>
    /// The largest rectangle one command may paint: <b>64 × 64 = 4 096 tiles = one full chunk</b>
    /// (<c>docs/research/grid-map-mutation.md</c> §5 — the journal's cost must track what changed, and a
    /// single command must not be able to order a world-scale repaint).
    /// </summary>
    public const int MaxTilesPerCommand = ChunkStore.TilesPerChunk;

    private readonly ChunkStore store;
    private readonly IOccupancyLayer? occupancy;
    private readonly Action<MapBounds>? onChunkChanged;

    /// <summary>
    /// Creates the command layer over one store.
    /// </summary>
    /// <param name="store">The world's chunk store — the only write path.</param>
    /// <param name="occupancy">The occupancy layer (Layer A). Null is allowed only for a world that has no
    /// building index at all; it is <b>not</b> an "allow" switch — a null layer refuses nothing, and the
    /// engine always passes the real one.</param>
    /// <param name="onChunkChanged">
    /// Called with a chunk's tile rectangle after that chunk's tiles changed, so the caller can drop any
    /// cache of it (the <c>TileGrid</c> the chunk endpoints read through). The store's own read path is
    /// already correct without this — it is the <i>derived</i> caches that must be told.
    /// </param>
    public TerrainEditService(
        ChunkStore store,
        IOccupancyLayer? occupancy = null,
        Action<MapBounds>? onChunkChanged = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
        this.occupancy = occupancy;
        this.onChunkChanged = onChunkChanged;
    }

    /// <summary>
    /// Validates <paramref name="command"/> and, only if every check passes, applies it tile by tile
    /// through <see cref="ChunkStore.Write"/>. Returns the structured result; never throws for a refused
    /// command and never leaves a partial append.
    /// </summary>
    public TerrainEditResult Apply(TerrainEditCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        var rect = command.Rect;
        var world = store.Bounds;

        // 1. Bounds. An inverted rect is its own refusal so the caller is told "your rectangle" rather
        //    than "the world".
        if (rect.MaxX < rect.MinX || rect.MaxY < rect.MinY)
        {
            return TerrainEditResult.Refused(new TerrainEditRefusal(
                TerrainEditRefusalCode.InvalidRect,
                $"Rectangle {rect} is inverted.",
                Tile: new TileCoord(rect.MinX, rect.MinY)),
                store.EditRevision);
        }

        if (!world.Contains(rect))
        {
            var outside = (long)rect.Area - OverlapArea(rect, world);
            return TerrainEditResult.Refused(new TerrainEditRefusal(
                TerrainEditRefusalCode.OutOfBounds,
                $"Rectangle {rect} is not inside the world {world} ({outside} tile(s) outside).",
                Tile: FirstTileOutside(rect, world),
                Count: (int)Math.Min(outside, int.MaxValue)),
                store.EditRevision);
        }

        // 2. Ground cover only (PO ruling 2026-12-03). Water level and elevation are world-owned; the
        //    water bit and the overlay bits are refused BY NAME.
        if (!TerrainGroundCover.IsGroundCover(command.Value))
        {
            return TerrainEditResult.Refused(new TerrainEditRefusal(
                TerrainEditRefusalCode.NotGroundCover,
                TerrainGroundCover.RejectionMessage(command.Value),
                // The offending value is named in the message; the offending tile is the first the command
                // would have written, so a caller can point at where the repaint would have landed.
                Tile: new TileCoord(rect.MinX, rect.MinY),
                Count: null),
                store.EditRevision);
        }

        // 3. No building footprint in the rectangle (occupancy layer, Layer A). Asked over placements,
        //    not per tile, so the check costs O(buildings) rather than O(area).
        if (occupancy is not null && occupancy.TryFindOccupiedTile(rect, out var occupied))
        {
            return TerrainEditResult.Refused(new TerrainEditRefusal(
                TerrainEditRefusalCode.Occupied,
                $"Tile {occupied} is inside a building footprint; paving under a building is out of scope.",
                Tile: occupied,
                Count: null),
                store.EditRevision);
        }

        // 4. Area cap — one command cannot order a world-scale repaint.
        if (rect.Area > MaxTilesPerCommand)
        {
            return TerrainEditResult.Refused(new TerrainEditRefusal(
                TerrainEditRefusalCode.AreaTooLarge,
                $"Rectangle {rect} is {rect.Area} tiles; one command paints at most {MaxTilesPerCommand} " +
                $"({ChunkStore.ChunkSize}x{ChunkStore.ChunkSize} = one chunk).",
                Tile: null,
                Count: rect.Area),
                store.EditRevision);
        }

        return ApplyValidated(command);
    }

    /// <summary>
    /// The append half, reached only after every check passed. Walks the chunks the rectangle covers,
    /// materialises each once, and writes only the tiles whose value differs.
    /// </summary>
    private TerrainEditResult ApplyValidated(TerrainEditCommand command)
    {
        var rect = command.Rect;
        var minChunk = store.ChunkOf(new TileCoord(rect.MinX, rect.MinY));
        var maxChunk = store.ChunkOf(new TileCoord(rect.MaxX, rect.MaxY));

        var changed = 0;
        var touched = new List<ChunkKey>();

        for (var cy = minChunk.Cy; cy <= maxChunk.Cy; cy++)
        {
            for (var cx = minChunk.Cx; cx <= maxChunk.Cx; cx++)
            {
                var chunk = new ChunkKey(cx, cy);
                var chunkBounds = store.BoundsOf(chunk);
                var overlap = Intersect(rect, chunkBounds);
                if (overlap.Area <= 0)
                    continue;

                var tiles = store.Materialise(chunk);
                var chunkChanged = 0;

                for (var y = overlap.MinY; y <= overlap.MaxY; y++)
                {
                    var row = (y - chunkBounds.MinY) * chunkBounds.Width;
                    for (var x = overlap.MinX; x <= overlap.MaxX; x++)
                    {
                        var localX = x - chunkBounds.MinX;
                        if (tiles[row + localX] == command.Value)
                            continue;

                        var tileIndex = (ushort)((y - chunkBounds.MinY) * ChunkStore.ChunkSize + localX);
                        store.Write(chunk, tileIndex, command.Value, command.Intent);
                        chunkChanged++;
                    }
                }

                if (chunkChanged == 0)
                    continue;

                changed += chunkChanged;
                touched.Add(chunk);

                // The store is correct; the DERIVED chunk caches (TileGrid) are not. Tell the caller.
                onChunkChanged?.Invoke(chunkBounds);
            }
        }

        return new TerrainEditResult
        {
            Accepted = true,
            EditRevision = store.EditRevision,
            TilesChanged = changed,
            ChunksTouched = touched.Count,
            Chunks = touched
        };
    }

    private static MapBounds Intersect(MapBounds a, MapBounds b) =>
        new(Math.Max(a.MinX, b.MinX),
            Math.Max(a.MinY, b.MinY),
            Math.Min(a.MaxX, b.MaxX),
            Math.Min(a.MaxY, b.MaxY));

    private static long OverlapArea(MapBounds a, MapBounds b)
    {
        var overlap = Intersect(a, b);
        return overlap.Width <= 0 || overlap.Height <= 0 ? 0 : (long)overlap.Width * overlap.Height;
    }

    private static TileCoord FirstTileOutside(MapBounds rect, MapBounds world)
    {
        var x = rect.MinX < world.MinX ? rect.MinX
            : rect.MaxX > world.MaxX ? rect.MaxX
            : rect.MinX;
        var y = rect.MinY < world.MinY ? rect.MinY
            : rect.MaxY > world.MaxY ? rect.MaxY
            : rect.MinY;
        return new TileCoord(x, y);
    }
}
