using System.Text;

namespace Genelife.Map.Store;

/// <summary>
/// The chunk store: what it should have been from the start — an <b>edit overlay over the world's dense
/// tile plane</b>, not a renderer. The world is generated once at creation
/// (<see cref="Generation.BulkTileGenerator"/>), the plane it produces is the world's tiles, and this store
/// owns the mutations on top of it (ticket <c>docs/tickets/0006-bulk-map-generation-at-creation.md</c>).
///
/// <para>
/// <b>Three layers, one of them disposable</b> (<c>docs/research/grid-map-mutation.md</c> §2):
/// </para>
/// <list type="number">
/// <item><description><b>Base</b> — the dense <c>TileFlags[width * height]</c> plane from creation, supplied
/// as <c>baseTiles</c>. It is the read path: <c>TileGrid</c> wraps the same instance, so a read is an
/// array index.</description></item>
/// <item><description><b>Journal</b> — <see cref="TileJournal"/>: append-only deltas for the chunks that
/// changed. Memory is proportional to what changed.</description></item>
/// <item><description><b>Baked records</b> — <see cref="ChunkRecord"/>: a palette + bit-packed chunk,
/// written by <see cref="Compact"/> once a chunk's delta count crosses
/// <see cref="CompactionThreshold"/>, after which its deltas are dropped.</description></item>
/// </list>
///
/// <para>
/// <b>Dense mode — a product world.</b> The base plane is a mutable array and a write
/// <b>patches it in place</b>, so the edit is visible to every reader the moment
/// <see cref="Write"/>
/// returns and no cache has to be invalidated. The journal is kept as the <i>record</i> of what changed
/// since the base: it is what <see cref="Compact"/> bakes, what <see cref="Capture"/> persists and what
/// <see cref="Rehydrate"/> replays. Deltas are therefore never applied twice on a read — the plane already
/// holds them — and <see cref="Materialise(ChunkKey)"/> is a copy of the chunk's slice of the plane.
/// </para>
///
/// <para>
/// <b>Renderer mode — synthetic bases only (tests, fixtures).</b> A store created from a
/// <c>baseRenderer</c> has no plane to patch, so a write is journal-only and a read is
/// <c>base ⊕ deltas</c>, exactly as P1 shipped it. No generated world uses this mode.
/// </para>
///
/// <para>
/// <b>Chunk-local addressing, always.</b> <c>cx = floor((x - MinX) / 64)</c> and
/// <c>idx = ((y - MinY) &amp; 63) * 64 + ((x - MinX) &amp; 63)</c>. A world index
/// (<c>y * WorldWidth + x</c>) would make the world's extent part of the data layout and force every
/// stored chunk to be reindexed on the next grow; it is banned here (§3 of the design, §5 of the plan).
/// </para>
///
/// <para>
/// <b>Thread-safety:</b> not thread-safe. It sits under the engine's world write lock, exactly like the
/// <c>TileGrid</c> chunk cache it replaces, and P1 adds no concurrency of its own.
/// </para>
/// </summary>
public sealed class ChunkStore
{
    /// <summary>Tiles per chunk on each axis. Fixed by the design and by <c>MapChunkProtocol.ChunkSize</c>.</summary>
    public const int ChunkSize = 64;

    /// <summary>Tiles in one full chunk — <c>64 * 64</c>.</summary>
    public const int TilesPerChunk = ChunkSize * ChunkSize;

    /// <summary>
    /// Delta count at which a chunk is compacted: <b>the smaller of 512 entries or 20 % of the chunk</b>
    /// (<c>0.20 * 4096 = 819</c>), i.e. 512 in practice (<c>docs/research/grid-map-mutation.md</c> §6).
    /// Too low re-bakes constantly; too high leaves reads applying hundreds of deltas and the journal
    /// growing without bound on a hot chunk.
    /// </summary>
    public const int CompactionThreshold = 512;

    private readonly MapBounds worldBounds;
    private readonly Func<MapBounds, TileFlags[]>? baseRenderer;
    private readonly TileFlags[]? baseTiles;
    private readonly Dictionary<ChunkKey, ChunkRecord> baked = new();
    private readonly TileJournal journal = new();
    private readonly int[] chunkRevision;
    private int globalRevision;

    /// <summary>
    /// Creates the store over a world's <b>dense tile plane</b> — the array
    /// <see cref="Generation.BulkTileGenerator"/> produced at creation, which
    /// <c>TileGrid.FromArray</c> wraps as the read path. The array is not copied: a write patches it in
    /// place (see the class summary), so this must be the very instance the grid reads.
    /// </summary>
    public ChunkStore(MapBounds worldBounds, TileFlags[] baseTiles, int chunkSize = ChunkSize)
    {
        ArgumentNullException.ThrowIfNull(baseTiles);
        ArgumentOutOfRangeIfNotFixed(chunkSize);
        if (baseTiles.Length != worldBounds.Area)
            throw new ArgumentException(
                $"the base plane holds {baseTiles.Length} tiles, but the world is {worldBounds.Width}x{worldBounds.Height} " +
                $"({worldBounds.Area} tiles).",
                nameof(baseTiles));

        this.worldBounds = worldBounds;
        this.baseTiles = baseTiles;
        ChunksPerSideX = ChunksPerSide(worldBounds.Width);
        ChunksPerSideY = ChunksPerSide(worldBounds.Height);
        chunkRevision = new int[ChunksPerSideX * ChunksPerSideY];
    }

    /// <summary>
    /// Creates a store over a <b>synthetic</b> base: <paramref name="baseRenderer"/> renders a chunk on
    /// demand and returns exactly <c>chunk.Area</c> flags in chunk-local row-major order. This is the
    /// renderer mode the tests and fixtures use (a store with no plane cannot patch one); no generated
    /// world goes through it — <c>MapGenerator</c> hands the dense constructor the world's plane.
    /// </summary>
    public ChunkStore(MapBounds worldBounds, Func<MapBounds, TileFlags[]> baseRenderer, int chunkSize = ChunkSize)
    {
        ArgumentNullException.ThrowIfNull(baseRenderer);
        ArgumentOutOfRangeIfNotFixed(chunkSize);

        this.worldBounds = worldBounds;
        this.baseRenderer = baseRenderer;
        ChunksPerSideX = ChunksPerSide(worldBounds.Width);
        ChunksPerSideY = ChunksPerSide(worldBounds.Height);
        chunkRevision = new int[ChunksPerSideX * ChunksPerSideY];
    }

    /// <summary>
    /// True when this store owns a dense base plane (a generated world) rather than a synthetic
    /// renderer; only then is a write patched into the plane readers index.
    /// </summary>
    public bool IsDense => baseTiles is not null;

    /// <summary>The world this store addresses.</summary>
    public MapBounds Bounds => worldBounds;

    /// <summary>Chunks across the world's width.</summary>
    public int ChunksPerSideX { get; }

    /// <summary>Chunks across the world's height.</summary>
    public int ChunksPerSideY { get; }

    /// <summary>The world's single monotonic edit counter; 0 means "never written".</summary>
    public int EditRevision => journal.EditRevision;

    /// <summary>The live journal — for measurement and for the next card's diff channel. Never written directly.</summary>
    public TileJournal Journal => journal;

    /// <summary>Chunks currently holding a baked record.</summary>
    public int BakedChunkCount => baked.Count;

    /// <summary>Total bytes of the baked records — the chunk-record half of a future save.</summary>
    public long BakedBytes
    {
        get
        {
            long total = 0;
            foreach (var record in baked.Values)
                total += record.Bytes.Length;
            return total;
        }
    }

    /// <summary>Chunk coordinates needed to cover <paramref name="extent"/> tiles.</summary>
    public static int ChunksPerSide(int extent) => extent <= 0 ? 0 : (extent + ChunkSize - 1) / ChunkSize;

    /// <summary>The chunk that contains a world tile. Floor division, so it is defined outside the world too.</summary>
    public ChunkKey ChunkOf(TileCoord tile) =>
        new(FloorDiv(tile.X - worldBounds.MinX, ChunkSize), FloorDiv(tile.Y - worldBounds.MinY, ChunkSize));

    /// <summary>True when the address names a chunk inside this world's grid.</summary>
    public bool Contains(ChunkKey chunk) =>
        chunk.Cx >= 0 && chunk.Cy >= 0 && chunk.Cx < ChunksPerSideX && chunk.Cy < ChunksPerSideY;

    /// <summary>
    /// The world-tile rectangle of a chunk, clipped to the world — the same rectangle the base renderer
    /// and the wire's chunk payload use, so an edge chunk is a smaller rectangle rather than a padded one.
    /// </summary>
    public MapBounds BoundsOf(ChunkKey chunk)
    {
        if (!Contains(chunk))
            throw new ArgumentOutOfRangeException(nameof(chunk), chunk,
                $"chunk is outside the {ChunksPerSideX}x{ChunksPerSideY} grid.");

        var minX = worldBounds.MinX + chunk.Cx * ChunkSize;
        var minY = worldBounds.MinY + chunk.Cy * ChunkSize;
        return new MapBounds(
            minX,
            minY,
            Math.Min(minX + ChunkSize - 1, worldBounds.MaxX),
            Math.Min(minY + ChunkSize - 1, worldBounds.MaxY));
    }

    /// <summary>
    /// The chunk-local index of a world tile — <c>((y - MinY) &amp; 63) * 64 + ((x - MinX) &amp; 63)</c>.
    /// Chunk-local by construction: the world's width never enters the arithmetic.
    /// </summary>
    public ushort ChunkLocalIndex(TileCoord tile) =>
        (ushort)((((tile.Y - worldBounds.MinY) & (ChunkSize - 1)) * ChunkSize)
                 + ((tile.X - worldBounds.MinX) & (ChunkSize - 1)));

    // ---------------------------------------------------------------- revisions

    /// <summary>
    /// The chunk's revision: the edit revision its most recent write was appended under, or 0 if it has
    /// never been written. One int per chunk, fed from the store's single monotonic counter, which is what
    /// lets a client cache on revision instead of on the whole spec hash. The versions endpoint that
    /// publishes these is the next card; this is only the accessor.
    /// </summary>
    public int RevisionOf(ChunkKey chunk)
    {
        if (!Contains(chunk))
            throw new ArgumentOutOfRangeException(nameof(chunk), chunk,
                $"chunk is outside the {ChunksPerSideX}x{ChunksPerSideY} grid.");

        return chunkRevision[ChunkIndex(chunk)];
    }

    /// <summary>Non-throwing form of <see cref="RevisionOf"/>; false for an address outside the grid.</summary>
    public bool TryGetRevision(ChunkKey chunk, out int revision)
    {
        if (!Contains(chunk))
        {
            revision = 0;
            return false;
        }

        revision = chunkRevision[ChunkIndex(chunk)];
        return true;
    }

    // ---------------------------------------------------------------- persistence (P4)

    /// <summary>
    /// Captures the store's editable state for a save
    /// (<c>docs/plans/worldgen-rewrite/README.md</c> §4 P4): the global counter, only the chunks whose
    /// revision is non-zero, every baked record's canonical bytes and every live journal delta — never
    /// the tile grid. The result is canonical (see <see cref="ChunkStoreSnapshot"/>), so capturing twice
    /// and capturing after a reload can be compared directly.
    /// </summary>
    public ChunkStoreSnapshot Capture()
    {
        var revisions = new List<ChunkRevisionEntry>();
        for (var cy = 0; cy < ChunksPerSideY; cy++)
        {
            for (var cx = 0; cx < ChunksPerSideX; cx++)
            {
                var revision = chunkRevision[(cy * ChunksPerSideX) + cx];
                if (revision != 0)
                    revisions.Add(new ChunkRevisionEntry(new ChunkKey(cx, cy), revision));
            }
        }

        // Baked records with a zero revision are the base chunk re-encoded (compact() on a never-written
        // chunk is a no-op that still stores a record). They are identical to regenerating that chunk,
        // so they are not persisted — the save never grows because somebody compacted an empty chunk.
        var bakedChunks = baked
            .Where(pair => chunkRevision[ChunkIndex(pair.Key)] != 0)
            .OrderBy(pair => pair.Key.Cy)
            .ThenBy(pair => pair.Key.Cx)
            .Select(pair => new BakedChunkRecord(pair.Key, pair.Value.Bytes.ToArray()))
            .ToList();

        var journalChunks = journal.TouchedChunks
            .Select(chunk => new JournalChunkDeltas(chunk, journal.ForChunk(chunk).ToArray()))
            .ToList();

        return new ChunkStoreSnapshot(EditRevision, revisions, bakedChunks, journalChunks);
    }

    /// <summary>
    /// Rehydrates a store from a save: baked records, journal deltas re-appended in their captured order
    /// with their original revisions, the global counter and every per-chunk revision restored.
    ///
    /// <para>
    /// <b>Dense mode</b> also replays the edit into the base plane — baked chunks first, then the journal
    /// deltas since, which is exactly the order the save captured them in — because the plane is what
    /// readers index. Restore regenerates the world from its spec through the same bulk path (the cost
    /// moves to boot, which is ticket 0006's accepted trade), so this is O(what changed) on top of a
    /// regeneration, never a second render.
    /// </para>
    ///
    /// <para>
    /// <b>Renderer mode</b> applies nothing to a base: the baked record and the delta journal are the
    /// overlay a read assembles.
    /// </para>
    ///
    /// <para>
    /// Only an empty store may be rehydrated into; the caller builds the world from the persisted spec
    /// first (exactly today's regeneration path) and then applies the save on top.
    /// </para>
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// The payload names a chunk outside the grid, a baked record whose extent disagrees with the world,
    /// a delta outside its chunk, a duplicate chunk, or revisions that cannot have been captured by this
    /// store.
    /// </exception>
    public void Rehydrate(ChunkStoreSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (EditRevision != 0 || baked.Count != 0 || journal.Count != 0)
            throw new InvalidOperationException("the store already holds state; rehydrate into a freshly generated world.");

        if (snapshot.EditRevision < 0)
            throw new InvalidDataException($"saved edit revision {snapshot.EditRevision} cannot be negative.");

        var seenRevisions = new HashSet<ChunkKey>();
        foreach (var entry in snapshot.ChunkRevisions)
        {
            if (!Contains(entry.Chunk))
                throw new InvalidDataException(
                    $"saved revision names chunk {entry.Chunk}, outside the {ChunksPerSideX}x{ChunksPerSideY} grid.");
            if (!seenRevisions.Add(entry.Chunk))
                throw new InvalidDataException($"saved revisions name chunk {entry.Chunk} twice.");
            if (entry.Revision <= 0 || entry.Revision > snapshot.EditRevision)
                throw new InvalidDataException(
                    $"saved revision {entry.Revision} for chunk {entry.Chunk} is outside 1..{snapshot.EditRevision}.");
        }

        var seenBaked = new HashSet<ChunkKey>();
        foreach (var bakedChunk in snapshot.BakedChunks)
        {
            ArgumentNullException.ThrowIfNull(bakedChunk.Bytes, nameof(bakedChunk.Bytes));
            if (!Contains(bakedChunk.Chunk))
                throw new InvalidDataException(
                    $"saved baked chunk {bakedChunk.Chunk} is outside the {ChunksPerSideX}x{ChunksPerSideY} grid.");
            if (!seenBaked.Add(bakedChunk.Chunk))
                throw new InvalidDataException($"saved baked chunk {bakedChunk.Chunk} appears twice.");

            var record = ChunkRecord.FromBytes(bakedChunk.Bytes);
            var bounds = BoundsOf(bakedChunk.Chunk);
            if (record.Width != bounds.Width || record.Height != bounds.Height)
                throw new InvalidDataException(
                    $"saved baked chunk {bakedChunk.Chunk} is {record.Width}x{record.Height}, but the world's chunk is {bounds.Width}x{bounds.Height}.");

            baked[bakedChunk.Chunk] = record;
        }

        var deltas = new List<TileDelta>();
        var seenJournalChunks = new HashSet<ChunkKey>();
        foreach (var segment in snapshot.Journal)
        {
            ArgumentNullException.ThrowIfNull(segment.Deltas, nameof(segment.Deltas));
            if (!Contains(segment.Chunk))
                throw new InvalidDataException(
                    $"saved journal chunk {segment.Chunk} is outside the {ChunksPerSideX}x{ChunksPerSideY} grid.");
            if (!seenJournalChunks.Add(segment.Chunk))
                throw new InvalidDataException($"saved journal names chunk {segment.Chunk} twice.");

            // A chunk baked once and edited again legitimately holds BOTH a baked record and a live
            // segment; Materialise forks from the record and applies these deltas since. Only a duplicate
            // segment is invalid.
            var bounds = BoundsOf(segment.Chunk);
            foreach (var delta in segment.Deltas)
            {
                if (delta.Chunk != segment.Chunk)
                    throw new InvalidDataException(
                        $"saved delta names chunk {delta.Chunk} inside chunk {segment.Chunk}'s segment.");
                var localX = delta.TileIndex & (ChunkSize - 1);
                var localY = delta.TileIndex >> 6;
                if (localX >= bounds.Width || localY >= bounds.Height)
                    throw new InvalidDataException(
                        $"saved delta in chunk {segment.Chunk} names tile {delta.TileIndex}, outside its {bounds.Width}x{bounds.Height} extent.");
                deltas.Add(delta);
            }
        }

        // Revisions must exist for every chunk the save wrote; a write always bumps its chunk.
        foreach (var chunk in seenBaked)
        {
            if (!seenRevisions.Contains(chunk))
                throw new InvalidDataException($"saved baked chunk {chunk} has no revision.");
        }

        if (baseTiles is not null)
            ReplayIntoBase(snapshot);

        globalRevision = snapshot.EditRevision;
        journal.Restore(deltas, snapshot.EditRevision);

        foreach (var chunk in seenJournalChunks)
        {
            if (!seenRevisions.Contains(chunk))
                throw new InvalidDataException($"saved journal chunk {chunk} has no revision.");
        }

        foreach (var entry in snapshot.ChunkRevisions)
            chunkRevision[ChunkIndex(entry.Chunk)] = entry.Revision;
    }

    // ---------------------------------------------------------------- reads

    /// <summary>
    /// The chunk's tiles as a fresh chunk-local, row-major array.
    ///
    /// <para>
    /// <b>Dense mode:</b> a copy of the chunk's slice of the world plane — which already holds every edit,
    /// because <see cref="Write"/> patches it — so this is the only application of a delta and this chunk
    /// is never assembled from base ⊕ journal twice.
    /// </para>
    ///
    /// <para>
    /// <b>Renderer mode:</b> fork from the baked record if the chunk has one, otherwise from the renderer,
    /// then apply the deltas appended <b>since</b> that fork (a chunk baked once and edited again has
    /// both).
    /// </para>
    /// </summary>
    public TileFlags[] Materialise(ChunkKey chunk)
    {
        var bounds = BoundsOf(chunk);

        if (baseTiles is not null)
        {
            var slice = new TileFlags[bounds.Area];
            for (var y = 0; y < bounds.Height; y++)
            {
                var source = ((bounds.MinY + y - worldBounds.MinY) * worldBounds.Width) + (bounds.MinX - worldBounds.MinX);
                Array.Copy(baseTiles, source, slice, y * bounds.Width, bounds.Width);
            }

            return slice;
        }

        TileFlags[] tiles;
        if (baked.TryGetValue(chunk, out var record))
        {
            tiles = record.Decode();
        }
        else
        {
            tiles = baseRenderer!(bounds);
            if (tiles.Length != bounds.Area)
                throw new InvalidOperationException(
                    $"the base renderer returned {tiles.Length} tiles for chunk {chunk} of {bounds.Width}x{bounds.Height}.");
        }

        var deltas = journal.ForChunk(chunk);
        if (deltas.Count == 0)
            return tiles;

        for (var i = 0; i < deltas.Count; i++)
        {
            var delta = deltas[i];
            var localY = delta.TileIndex >> 6;
            var localX = delta.TileIndex & (ChunkSize - 1);
            if (localX >= bounds.Width || localY >= bounds.Height)
                throw new InvalidOperationException(
                    $"journal delta for chunk {chunk} names tile {delta.TileIndex}, outside its {bounds.Width}x{bounds.Height} extent.");

            tiles[localY * bounds.Width + localX] = delta.Value;
        }

        return tiles;
    }

    /// <summary>
    /// The chunk containing <paramref name="chunk"/>'s rectangle — the overload for a caller holding a
    /// clipped <see cref="MapBounds"/> rather than a chunk address (the edit command layer's per-chunk
    /// walk).
    /// </summary>
    public TileFlags[] Materialise(MapBounds chunk) =>
        Materialise(new ChunkKey(
            FloorDiv(chunk.MinX - worldBounds.MinX, ChunkSize),
            FloorDiv(chunk.MinY - worldBounds.MinY, ChunkSize)));

    /// <summary>
    /// The tile at a world coordinate. <b>Out-of-bounds reads are silent</b>: outside the world this
    /// returns <see cref="TileFlags.None"/> and never throws, so neighbour sampling at every edge and
    /// corner is well-defined (<c>docs/research/grid-map-mutation.md</c> §3).
    ///
    /// <para>Dense mode is one array index. Renderer mode costs one chunk materialisation (O(4096));
    /// callers reading many tiles go through <c>TileGrid</c>.</para>
    /// </summary>
    public TileFlags TileAt(int x, int y)
    {
        if (x < worldBounds.MinX || x > worldBounds.MaxX || y < worldBounds.MinY || y > worldBounds.MaxY)
            return TileFlags.None;

        if (baseTiles is not null)
            return baseTiles[((y - worldBounds.MinY) * worldBounds.Width) + (x - worldBounds.MinX)];

        var tile = new TileCoord(x, y);
        var chunk = ChunkOf(tile);
        var bounds = BoundsOf(chunk);
        var tiles = Materialise(chunk);
        return tiles[(y - bounds.MinY) * bounds.Width + (x - bounds.MinX)];
    }

    /// <summary>The baked record for a chunk, if it has one. Exposed so a future save can write it.</summary>
    public ChunkRecord? BakedRecord(ChunkKey chunk) =>
        baked.TryGetValue(chunk, out var record) ? record : null;

    /// <summary>Live delta count for one chunk.</summary>
    public int DeltaCount(ChunkKey chunk) => journal.CountFor(chunk);

    // ---------------------------------------------------------------- writes

    /// <summary>
    /// Writes one tile: appends the delta to the journal, bumps the chunk's revision to the new global
    /// revision, and compacts the chunk when its delta count reaches
    /// <see cref="CompactionThreshold"/>.
    ///
    /// <para>
    /// The store is the primitive, not the command layer: it rejects only what it cannot address (a tile
    /// outside the world). Bounds/terrain legality and the ground-cover-only value domain belong to the P3
    /// command layer, which validates <b>before</b> calling here so a rejected command appends nothing.
    /// </para>
    /// </summary>
    public void Write(TileCoord tile, TileFlags value, TileEditIntent intent = default, bool autoCompact = true)
    {
        if (!worldBounds.Contains(tile))
            throw new ArgumentOutOfRangeException(nameof(tile), tile, "the tile is outside the world.");

        var chunk = ChunkOf(tile);
        Write(chunk, ChunkLocalIndex(tile), value, intent, autoCompact);
    }

    /// <summary>Writes one tile by chunk address + chunk-local index. See <see cref="Write(TileCoord, TileFlags, TileEditIntent, bool)"/>.</summary>
    public void Write(ChunkKey chunk, ushort tileIndex, TileFlags value, TileEditIntent intent = default, bool autoCompact = true)
    {
        if (!Contains(chunk))
            throw new ArgumentOutOfRangeException(nameof(chunk), chunk,
                $"chunk is outside the {ChunksPerSideX}x{ChunksPerSideY} grid.");

        var bounds = BoundsOf(chunk);
        var localX = tileIndex & (ChunkSize - 1);
        var localY = tileIndex >> 6;
        if (localX >= bounds.Width || localY >= bounds.Height)
            throw new ArgumentOutOfRangeException(nameof(tileIndex), tileIndex,
                $"chunk {chunk} is {bounds.Width}x{bounds.Height}; tile index {tileIndex} is outside it.");

        journal.Append(chunk, tileIndex, value, intent);

        // Dense mode: the plane IS the read path (TileGrid indexes the same instance), so a write has to
        // land there or the edit would be invisible until a rebuild. The journal entry above stays the
        // record of what changed — it is what compaction bakes and what a save captures.
        baseTiles?[((bounds.MinY + localY - worldBounds.MinY) * worldBounds.Width)
                   + (bounds.MinX + localX - worldBounds.MinX)] = value;

        // Every write bumps THAT chunk's entry to the new global revision — one int per chunk, no clock.
        chunkRevision[ChunkIndex(chunk)] = ++globalRevision;

        if (autoCompact && journal.CountFor(chunk) >= CompactionThreshold)
            Compact(chunk);
    }

    // ---------------------------------------------------------------- compaction

    /// <summary>
    /// Bakes a chunk: materialise it, encode it as a <see cref="ChunkRecord"/>, store the record, then drop
    /// the chunk's journal segment. Returns the number of deltas dropped.
    ///
    /// <para>
    /// <b>Idempotent:</b> compacting an already baked, delta-free chunk changes nothing and returns 0, so
    /// its bytes are identical before and after. <b>Lossless:</b> the record is encoded from exactly the
    /// tiles <see cref="Materialise(ChunkKey)"/> produced, so what a reader saw before equals the baked
    /// record after, bit for bit. (Dense mode does not read from the record — the plane already holds the
    /// tiles — so the record is the save's compact form and the next <see cref="Capture"/>'s payload.)
    /// </para>
    /// </summary>
    public int Compact(ChunkKey chunk)
    {
        var bounds = BoundsOf(chunk);

        if (baked.ContainsKey(chunk) && journal.CountFor(chunk) == 0)
            return 0;

        var tiles = Materialise(chunk);
        baked[chunk] = ChunkRecord.Encode(tiles, bounds.Width, bounds.Height);
        return journal.Drop(chunk);
    }

    /// <summary>Compacts every chunk that currently holds a delta. Returns the number of deltas dropped.</summary>
    public int CompactAll()
    {
        var dropped = 0;
        foreach (var chunk in journal.TouchedChunks.ToArray())
            dropped += Compact(chunk);
        return dropped;
    }

    /// <summary>Diagnostic summary of the store's resident state.</summary>
    public override string ToString()
    {
        var sb = new StringBuilder();
        sb.Append($"{ChunksPerSideX}x{ChunksPerSideY} chunks, {baked.Count} baked ({BakedBytes} B), ");
        sb.Append($"{journal.Count} journal deltas ({journal.EstimatedBytes} B), editRevision {journal.EditRevision}");
        return sb.ToString();
    }

    private int ChunkIndex(ChunkKey chunk) => (chunk.Cy * ChunksPerSideX) + chunk.Cx;

    /// <summary>
    /// Dense mode's rehydrate: writes the save's edits into the world plane — baked chunks first, then
    /// the journal deltas since, which is the order the save captured them in. <see cref="Rehydrate"/>
    /// has already validated every address, so each one is inside the grid and its chunk.
    /// </summary>
    private void ReplayIntoBase(ChunkStoreSnapshot snapshot)
    {
        foreach (var bakedChunk in snapshot.BakedChunks)
        {
            var tiles = ChunkRecord.FromBytes(bakedChunk.Bytes).Decode();
            var bounds = BoundsOf(bakedChunk.Chunk);
            for (var y = 0; y < bounds.Height; y++)
            {
                var target = ((bounds.MinY + y - worldBounds.MinY) * worldBounds.Width)
                             + (bounds.MinX - worldBounds.MinX);
                Array.Copy(tiles, y * bounds.Width, baseTiles!, target, bounds.Width);
            }
        }

        foreach (var segment in snapshot.Journal)
        {
            var bounds = BoundsOf(segment.Chunk);
            foreach (var delta in segment.Deltas)
            {
                var localY = delta.TileIndex >> 6;
                var localX = delta.TileIndex & (ChunkSize - 1);
                baseTiles![((bounds.MinY + localY - worldBounds.MinY) * worldBounds.Width)
                           + (bounds.MinX + localX - worldBounds.MinX)] = delta.Value;
            }
        }
    }

    private static void ArgumentOutOfRangeIfNotFixed(int chunkSize)
    {
        if (chunkSize != ChunkSize)
            throw new ArgumentOutOfRangeException(nameof(chunkSize), chunkSize,
                $"the store's addressing is fixed at {ChunkSize}-tile chunks (chunk-local (& {ChunkSize - 1}) indexing).");
    }

    private static int FloorDiv(int value, int divisor)
    {
        var quotient = value / divisor;
        if (value % divisor != 0 && (value < 0) != (divisor < 0))
            quotient--;
        return quotient;
    }
}
