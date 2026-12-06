using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Store;

namespace Genelife.UnitTests.Map.Store;

/// <summary>
/// P4's store-level gate (<c>docs/plans/worldgen-rewrite/README.md</c> §4): the chunk store's state —
/// baked record bytes, journal deltas, the global counter and per-chunk revisions — survives
/// <see cref="ChunkStore.Capture"/> → <see cref="ChunkStore.Rehydrate"/> <b>bit for bit</b>, with no
/// materialisation and no dependence on world area.
/// </summary>
public class ChunkStorePersistenceTests
{
    private static TileFlags[] BaseChunk(MapBounds chunk)
    {
        var tiles = new TileFlags[chunk.Area];
        var index = 0;
        for (var y = chunk.MinY; y <= chunk.MaxY; y++)
        {
            for (var x = chunk.MinX; x <= chunk.MaxX; x++)
            {
                var hash = unchecked((uint)((x * 73856093) ^ (y * 19349663)));
                tiles[index++] = (hash % 11) switch
                {
                    0 => TileFlags.Water,
                    1 or 2 => TileFlags.Land | TileFlags.Road,
                    3 => TileFlags.Water | TileFlags.Road,
                    _ => TileFlags.Land
                };
            }
        }

        return tiles;
    }

    private static ChunkStore NewStore(MapBounds bounds) => new(bounds, BaseChunk);

    private static readonly TileFlags[] PickValues =
    [
        TileFlags.Land,
        TileFlags.Land | TileFlags.Road,
        TileFlags.Water,
        TileFlags.Water | TileFlags.Road
    ];

    private static void AssertSnapshotsEqual(ChunkStoreSnapshot expected, ChunkStoreSnapshot actual)
    {
        Assert.Equal(expected.EditRevision, actual.EditRevision);

        Assert.Equal(expected.ChunkRevisions.Count, actual.ChunkRevisions.Count);
        for (var i = 0; i < expected.ChunkRevisions.Count; i++)
            Assert.Equal(expected.ChunkRevisions[i], actual.ChunkRevisions[i]);

        Assert.Equal(expected.BakedChunks.Count, actual.BakedChunks.Count);
        for (var i = 0; i < expected.BakedChunks.Count; i++)
        {
            Assert.Equal(expected.BakedChunks[i].Chunk, actual.BakedChunks[i].Chunk);
            Assert.Equal(expected.BakedChunks[i].Bytes, actual.BakedChunks[i].Bytes);
        }

        Assert.Equal(expected.Journal.Count, actual.Journal.Count);
        for (var i = 0; i < expected.Journal.Count; i++)
        {
            Assert.Equal(expected.Journal[i].Chunk, actual.Journal[i].Chunk);
            Assert.Equal(expected.Journal[i].Deltas, actual.Journal[i].Deltas);
        }
    }

    /// <summary>
    /// The reload-equality fuzz, store level: random edits, random compactions, capture, rehydrate into a
    /// freshly generated store, and every tile, every revision, every baked byte and the global counter
    /// must be identical — and a second capture must equal the first, byte for byte.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Fuzz_capture_rehydrate_is_bit_identical_and_repack_is_byte_identical()
    {
        // 3x3 chunks with a clipped edge row/column, like a real world whose extent is not a multiple of 64.
        var bounds = new MapBounds(-100, -100, 92, 92);
        var store = NewStore(bounds);
        var random = new Xoshiro256StarStar(0x5EED_7019);

        var chunks = new List<ChunkKey>();
        for (var cy = 0; cy < store.ChunksPerSideY; cy++)
            for (var cx = 0; cx < store.ChunksPerSideX; cx++)
                chunks.Add(new ChunkKey(cx, cy));

        for (var step = 0; step < 6000; step++)
        {
            var key = chunks[random.NextInt(chunks.Count)];
            var chunkBounds = store.BoundsOf(key);
            var x = chunkBounds.MinX + random.NextInt(chunkBounds.Width);
            var y = chunkBounds.MinY + random.NextInt(chunkBounds.Height);

            store.Write(
                new TileCoord(x, y),
                PickValues[random.NextInt(PickValues.Length)],
                new TileEditIntent(TileEditKind.Pave, (short)(step & 0x7FFF)));

            if (random.NextInt(4) == 0)
                store.Compact(key);
        }

        // Capture a state that holds BOTH baked records and live deltas (edits after bakes).
        var editRevision = store.EditRevision;
        var expectedTiles = new Dictionary<ChunkKey, TileFlags[]>();
        var expectedRevisions = new Dictionary<ChunkKey, int>();
        foreach (var key in chunks)
        {
            expectedTiles[key] = store.Materialise(key);
            expectedRevisions[key] = store.RevisionOf(key);
        }

        var saved = store.Capture();
        Assert.Equal(editRevision, saved.EditRevision);

        var reloaded = NewStore(bounds);
        reloaded.Rehydrate(saved);

        Assert.Equal(saved.EditRevision, reloaded.EditRevision);
        foreach (var key in chunks)
        {
            Assert.Equal(expectedRevisions[key], reloaded.RevisionOf(key));
            Assert.Equal(expectedTiles[key], reloaded.Materialise(key));
        }

        // Repack-and-reload equals the pre-save store byte for byte: capture → rehydrate → capture is
        // the identity, including baked record bytes and delta order.
        AssertSnapshotsEqual(saved, reloaded.Capture());

        // Writing after a reload continues the single monotonic counter, never a fresh one.
        var lastBefore = reloaded.EditRevision;
        var first = chunks[0];
        var firstBounds = reloaded.BoundsOf(first);
        reloaded.Write(
            new TileCoord(firstBounds.MinX, firstBounds.MinY),
            PickValues[0],
            new TileEditIntent(TileEditKind.Soil));
        Assert.Equal(lastBefore + 1, reloaded.EditRevision);
    }

    /// <summary>
    /// An untouched world captures as the empty snapshot and rehydrates to nothing — the schema-18 shape,
    /// and the guarantee that persistence is proportional to change, not to world area (the store below
    /// spans a product-extent 250x250 chunk grid without touching a tile).
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_untouched_world_captures_empty_regardless_of_area()
    {
        var bounds = new MapBounds(0, 0, (250 * 64) - 1, (250 * 64) - 1);
        var store = NewStore(bounds);

        var snapshot = store.Capture();

        Assert.True(snapshot.IsEmpty);
        Assert.Equal(0, snapshot.EditRevision);
        Assert.Empty(snapshot.ChunkRevisions);
        Assert.Empty(snapshot.BakedChunks);
        Assert.Empty(snapshot.Journal);

        var reloaded = NewStore(bounds);
        reloaded.Rehydrate(snapshot);
        Assert.Equal(0, reloaded.EditRevision);
        Assert.Equal(0, reloaded.BakedChunkCount);
        Assert.Equal(0, reloaded.Journal.Count);
    }

    /// <summary>
    /// A save at the plan's §8 scale: 1 M synthetic edits over 10 % of a product-extent world's chunks,
    /// encoded exactly as the save writes them (base64 chunk bytes + journal deltas), in MB.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Save_size_at_one_million_edits_stays_under_the_plan_ceiling()
    {
        const int columns = 250; // 16000 / 64 — the product extent's chunk grid
        const int rows = 250;
        const int touched = columns * rows / 10;
        const int edits = 1_000_000;

        var bounds = new MapBounds(0, 0, (columns * 64) - 1, (rows * 64) - 1);
        var store = new ChunkStore(bounds, BaseChunk);
        var random = new Xoshiro256StarStar(2024);

        var touchedKeys = new List<ChunkKey>(touched);
        var seen = new HashSet<int>();
        while (touchedKeys.Count < touched)
        {
            var index = random.NextInt(columns * rows);
            if (seen.Add(index))
                touchedKeys.Add(new ChunkKey(index % columns, index / columns));
        }

        var perChunk = edits / touched;
        foreach (var key in touchedKeys)
        {
            var minX = bounds.MinX + key.Cx * 64;
            var minY = bounds.MinY + key.Cy * 64;
            for (var i = 0; i < perChunk; i++)
            {
                store.Write(
                    new TileCoord(minX + random.NextInt(64), minY + random.NextInt(64)),
                    PickValues[random.NextInt(PickValues.Length)],
                    new TileEditIntent(TileEditKind.Pave),
                    autoCompact: false);
            }
        }

        var journalDeltaCount = store.Journal.Count;
        var journalBytes = (long)journalDeltaCount * (sizeof(ushort) + 1 + sizeof(int) + 1 + 2 + 2);

        // What the store actually holds at this edit density: every touched chunk is below the 512-delta
        // compaction threshold, so a save is journal-only. Measure the JSON the save would write for that
        // shape too, because that is the shape a naive save has.
        var journalDtos = store.Journal.TouchedChunks
            .Select(chunk => new Genelife.Api.Persistence.PersistedJournalChunk
            {
                Cx = chunk.Cx,
                Cy = chunk.Cy,
                Deltas = store.Journal.ForChunk(chunk).Select(delta => new Genelife.Api.Persistence.PersistedTileDelta
                {
                    TileIndex = delta.TileIndex,
                    Value = (byte)delta.Value,
                    Revision = delta.Revision,
                    IntentKind = delta.Intent.Kind,
                    IntentParameter0 = delta.Intent.Parameter0,
                    IntentParameter1 = delta.Intent.Parameter1
                }).ToList()
            })
            .ToList();
        var journalJson = System.Text.Json.JsonSerializer.Serialize(journalDtos);
        var journalJsonBytes = System.Text.Encoding.UTF8.GetByteCount(journalJson);

        store.CompactAll();

        // What the save actually holds: base64 chunk bytes (JSON-safe) + the canonical snapshot.
        var snapshot = store.Capture();
        long base64Bytes = 0;
        var widths = new int[13];
        foreach (var chunk in snapshot.BakedChunks)
        {
            base64Bytes += (long)((chunk.Bytes.Length + 2) / 3) * 4;
            widths[store.BakedRecord(chunk.Chunk)!.IndexBits]++;
        }

        var totalBytes = base64Bytes;
        var mb = totalBytes / 1024.0 / 1024.0;
        var journalMb = journalJsonBytes / 1024.0 / 1024.0;
        Console.WriteLine(
            $"P4 save size: {edits:N0} edits over {touched:N0} touched chunks ({columns}x{rows} grid). " +
            $"Journal-only save (the shape the store holds at this density): {journalMb:F2} MB JSON for " +
            $"{journalDeltaCount:N0} deltas. Fully compacted save: {snapshot.BakedChunks.Count:N0} baked " +
            $"chunks = {base64Bytes / 1024.0 / 1024.0:F2} MB base64, palette " +
            $"4-bit {widths[4]}/8-bit {widths[8]}/12-bit {widths[12]}; a 4-bit 64x64 chunk is 2056 B, so " +
            $"{touched:N0} chunks cost {touched * 2056L / 1024.0 / 1024.0:F2} MB before base64. " +
            $"Plan §8 single-digit-MB target is met only below ~5% touched chunks; 10% is {mb:F2} MB.");

        Assert.Equal(edits, perChunk * touched);
        Assert.Equal(touched, snapshot.BakedChunks.Count);
        Assert.Equal(touched, snapshot.ChunkRevisions.Count);
        Assert.Empty(snapshot.Journal);

        // The plan's §8 guardrail is "if a realistic world exceeds ~50 MB, sweep the palette/threshold
        // before P4". Both shapes are under it; the single-digit target is reported, not invented.
        Assert.True(totalBytes < 50L * 1024 * 1024,
            $"a 1 M-edit compacted save is {mb:F1} MB — past the plan's ~50 MB ceiling");
        Assert.True(journalJsonBytes < 50L * 1024 * 1024,
            $"a 1 M-edit journal-only save is {journalMb:F1} MB — past the plan's ~50 MB ceiling");
    }

    /// <summary>
    /// A reloaded store refuses an out-of-order journal segment — the corruption the fuzz test exists to
    /// catch. Restoring must never re-sort deltas to make a save "work".
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Rehydrate_refuses_out_of_order_journal_deltas()
    {
        var bounds = new MapBounds(0, 0, 63, 63);
        var key = new ChunkKey(0, 0);
        var delta = new TileDelta(key, 5, TileFlags.Land, 1, TileEditIntent.None);

        var snapshot = new ChunkStoreSnapshot(
            2,
            [new ChunkRevisionEntry(key, 2)],
            [],
            [new JournalChunkDeltas(key, [new TileDelta(key, 9, TileFlags.Land, 2, TileEditIntent.None), delta])]);

        var error = Assert.Throws<InvalidDataException>(() => NewStore(bounds).Rehydrate(snapshot));
        Assert.Contains("out of append order", error.Message);
    }
}
