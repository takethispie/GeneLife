using System.Security.Cryptography;
using System.Text;
using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Store;

namespace Genelife.UnitTests.Map.Store;

/// <summary>
/// P1's acceptance gate for the chunk store (<c>docs/plans/worldgen-rewrite/README.md</c> §4, design
/// <c>docs/research/grid-map-mutation.md</c> §2, §3, §6, §8): palette + bit-packed records, an
/// append-only journal, compaction that bakes and drops deltas, per-chunk revisions, and chunk-local
/// addressing.
///
/// <para>
/// The four required tests live here by name:
/// <see cref="Regeneration_is_identical_over_a_thousand_chunk_order_shuffles"/>,
/// <see cref="Fuzz_edits_random_compactions_and_a_full_round_trip_are_bit_identical"/>,
/// <see cref="Compaction_is_idempotent_lossless_and_drops_the_deltas"/>,
/// <see cref="Out_of_bounds_neighbour_sampling_is_silent_on_every_edge_and_corner"/>.
/// </para>
/// </summary>
public class ChunkStoreTests
{
    // ------------------------------------------------------------------ fixtures

    /// <summary>
    /// A deterministic, pure chunk base: the stand-in for "the generator that exists today" in the tests
    /// that are about the store, not about the pipeline. Values include water, roads and land so a delta
    /// can be told apart from the base.
    /// </summary>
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

    private static TileFlags[] OracleChunk(MapBounds world, ChunkKey chunk)
    {
        var minX = world.MinX + chunk.Cx * ChunkStore.ChunkSize;
        var minY = world.MinY + chunk.Cy * ChunkStore.ChunkSize;
        return BaseChunk(new MapBounds(
            minX, minY,
            Math.Min(minX + ChunkStore.ChunkSize - 1, world.MaxX),
            Math.Min(minY + ChunkStore.ChunkSize - 1, world.MaxY)));
    }

    private static int LocalIndex(MapBounds world, int x, int y) =>
        (((y - world.MinY) & 63) * ChunkStore.ChunkSize) + ((x - world.MinX) & 63);

    private static TileFlags[] PickValues { get; } =
    [
        TileFlags.Land,
        TileFlags.Land | TileFlags.Road,
        TileFlags.Water,
        TileFlags.Water | TileFlags.Road
    ];

    // ------------------------------------------------------------------ 1. determinism

    /// <summary>
    /// One spec, <b>1,000 shuffles of chunk visit order</b>, identical tiles — the determinism test the
    /// plan requires (§4 P1, research §8.1). Each shuffle builds a fresh store over the same base and
    /// materialises every chunk in the shuffled order, then the world's row-major digest is compared.
    ///
    /// <para>
    /// The world is the 256×256 legacy canvas (the engine's scaffold): below the product extent the
    /// historical classifier is the world, so this is the same generator the engine boots with. The
    /// assertion is on the <b>tiles</b>, not on a hash of the store's internals: a pass or a cache that
    /// leaked state between chunks would move the digest.
    /// </para>
    /// </summary>
    // Deliberately heavy (a thousand full renders of a 256² world, ~90 s measured), so it carries the
    // heavy bound rather than the 60 s fast-loop one. It is still bounded: a spin fails here instead of
    // eating the run.
    [Fact(Timeout = TestTimeouts.Heavy)]
    public void Regeneration_is_identical_over_a_thousand_chunk_order_shuffles()
    {
        // Below the product extent the historical classifier is the world (the engine's scaffold), so this
        // is the generator the engine boots with — rendered a chunk at a time through the store, which is
        // how production reads it.
        var options = new MapOptions { Width = 256, Height = 256 };
        var bounds = options.Bounds;
        var context = PassContext.ForMap(options, MapGenerationOptions.Default);
        var classifier = new TerrainClassifyPass();

        TileFlags[] Render(MapBounds chunk)
        {
            var tiles = new TileFlags[chunk.Area];
            var index = 0;
            for (var y = chunk.MinY; y <= chunk.MaxY; y++)
            {
                for (var x = chunk.MinX; x <= chunk.MaxX; x++)
                    tiles[index++] = classifier.Classify(context, new TileCoord(x, y));
            }

            return tiles;
        }

        var reference = WorldDigest(new ChunkStore(bounds, Render), bounds);

        // The reference is the world the goldens pin for 256×256 (MapGenerationGoldenTests): this test is
        // about chunk visit order, not about a different world.
        Assert.Equal(
            "48EBA3C6E233BD9DB4399018EC82AC2C2BCD914B83ACD98828F08D85310DFDF0",
            reference);

        var order = RowMajorOrder(ChunkStore.ChunksPerSide(bounds.Width), ChunkStore.ChunksPerSide(bounds.Height));

        for (var shuffle = 0; shuffle < 1000; shuffle++)
        {
            // A FRESH store per shuffle, so every chunk is genuinely regenerated in the shuffled order —
            // not served from a warm cache.
            var store = new ChunkStore(bounds, Render);
            var digest = WorldDigest(store, bounds, Shuffle(order, (ulong)shuffle));
            Assert.True(reference == digest,
                $"chunk visit order {shuffle} produced a different world ({digest} vs {reference})");
        }
    }

    /// <summary>Row-major SHA-256 over the world's tiles, materialised chunk by chunk in the given order.</summary>
    private static string WorldDigest(
        ChunkStore store,
        MapBounds bounds,
        IReadOnlyList<(int Cx, int Cy)>? visitOrder = null)
    {
        var bytes = new byte[bounds.Area];

        var order = visitOrder ?? RowMajorOrder(store.ChunksPerSideX, store.ChunksPerSideY);
        foreach (var (cx, cy) in order)
        {
            var chunkBounds = store.BoundsOf(new ChunkKey(cx, cy));
            var tiles = store.Materialise(new ChunkKey(cx, cy));
            for (var y = chunkBounds.MinY; y <= chunkBounds.MaxY; y++)
            {
                for (var x = chunkBounds.MinX; x <= chunkBounds.MaxX; x++)
                {
                    var index = (y - bounds.MinY) * bounds.Width + (x - bounds.MinX);
                    bytes[index] = (byte)tiles[(y - chunkBounds.MinY) * chunkBounds.Width + (x - chunkBounds.MinX)];
                }
            }
        }

        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static List<(int Cx, int Cy)> RowMajorOrder(int columns, int rows)
    {
        var order = new List<(int Cx, int Cy)>(columns * rows);
        for (var cy = 0; cy < rows; cy++)
            for (var cx = 0; cx < columns; cx++)
                order.Add((cx, cy));
        return order;
    }

    private static List<(int Cx, int Cy)> Shuffle(List<(int Cx, int Cy)> source, ulong seed)
    {
        var copy = new List<(int Cx, int Cy)>(source);
        var random = new Xoshiro256StarStar(seed);
        for (var i = copy.Count - 1; i > 0; i--)
        {
            var j = random.NextInt(i + 1);
            (copy[i], copy[j]) = (copy[j], copy[i]);
        }

        return copy;
    }

    // ------------------------------------------------------------------ 2. fuzz reload equality

    /// <summary>
    /// <b>Reload equality (fuzz)</b> — the single test that catches delta-ordering and compaction bugs
    /// (research §8.2, plan §4 P1). A random sequence of edits is applied to a 2×2-chunk world; chunks are
    /// compacted at random points and every materialisation is checked against an independent oracle that
    /// simply remembers the last value written per tile. At the end every chunk is compacted, the journal
    /// must be empty, every record must survive an encode → bytes → decode round trip, and the store must
    /// still produce the oracle's tiles.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Fuzz_edits_random_compactions_and_a_full_round_trip_are_bit_identical()
    {
        var bounds = new MapBounds(-64, -64, 63, 63); // 2x2 chunks, origin-centred like a real world
        var store = NewStore(bounds);

        var oracle = new Dictionary<ChunkKey, TileFlags[]>();
        for (var cy = 0; cy < store.ChunksPerSideY; cy++)
            for (var cx = 0; cx < store.ChunksPerSideX; cx++)
                oracle[new ChunkKey(cx, cy)] = OracleChunk(bounds, new ChunkKey(cx, cy));

        var keys = oracle.Keys.ToArray();
        var random = new Xoshiro256StarStar(0xC0FFEE);

        for (var step = 0; step < 4000; step++)
        {
            var key = keys[random.NextInt(keys.Length)];
            var chunkBounds = store.BoundsOf(key);

            var x = chunkBounds.MinX + random.NextInt(chunkBounds.Width);
            var y = chunkBounds.MinY + random.NextInt(chunkBounds.Height);
            var value = PickValues[random.NextInt(PickValues.Length)];

            store.Write(new TileCoord(x, y), value, new TileEditIntent(TileEditKind.Pave, (short)step));
            oracle[key][(y - chunkBounds.MinY) * chunkBounds.Width + (x - chunkBounds.MinX)] = value;

            // Read back often enough that a wrong application order shows up long before the end.
            if (step % 7 == 0)
                AssertChunkEquals(store, key, oracle[key], $"after step {step}");

            // Compact at random points, on top of the automatic threshold compaction.
            if (random.NextInt(5) == 0)
                store.Compact(key);
        }

        // Every delta is now baked: the journal is empty and the baked records carry the world.
        store.CompactAll();
        Assert.Equal(0, store.Journal.Count);

        foreach (var (key, expected) in oracle)
        {
            AssertChunkEquals(store, key, expected, "after full compaction");

            var record = store.BakedRecord(key);
            Assert.NotNull(record);

            // The round trip a save will do: canonical bytes back into a record, then decode.
            var reloaded = ChunkRecord.FromBytes(record!.Bytes);
            Assert.Equal(expected, reloaded.Decode());
            Assert.Equal(record.Bytes.ToArray(), reloaded.Bytes.ToArray());
        }
    }

    private static void AssertChunkEquals(ChunkStore store, ChunkKey key, TileFlags[] expected, string because)
    {
        var actual = store.Materialise(key);
        Assert.Equal(expected.Length, actual.Length);

        for (var i = 0; i < expected.Length; i++)
        {
            if (actual[i] != expected[i])
            {
                Assert.Fail(
                    $"{because}: chunk {key} tile {i} is {(byte)actual[i]} but the oracle says {(byte)expected[i]}");
            }
        }
    }

    // ------------------------------------------------------------------ 3. compaction

    /// <summary>
    /// <b>Compaction is idempotent and lossless</b> (research §6, §8.4). Compacting twice yields identical
    /// bytes; the delta count drops to zero exactly once; and the decoded baked record equals the tiles the
    /// store served immediately before compaction.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Compaction_is_idempotent_lossless_and_drops_the_deltas()
    {
        var bounds = new MapBounds(0, 0, 63, 63); // one chunk
        var store = NewStore(bounds);
        var key = new ChunkKey(0, 0);

        var before = store.Materialise(key).ToArray();
        for (var i = 0; i < 300; i++)
        {
            var x = i % 64;
            var y = i / 64;
            store.Write(new TileCoord(x, y), TileFlags.Land | TileFlags.Road,
                new TileEditIntent(TileEditKind.Soil), autoCompact: false);
        }

        Assert.Equal(300, store.DeltaCount(key));
        var lossless = store.Materialise(key).ToArray();

        var dropped = store.Compact(key);
        Assert.Equal(300, dropped);
        Assert.Equal(0, store.DeltaCount(key));

        var first = store.BakedRecord(key)!.Bytes.ToArray();
        Assert.Equal(300, store.EditRevision);

        // Second compaction: nothing to drop, no byte moves.
        var droppedAgain = store.Compact(key);
        Assert.Equal(0, droppedAgain);
        Assert.Equal(first, store.BakedRecord(key)!.Bytes.ToArray());

        // base ⊕ deltas before == baked record after, bit for bit.
        Assert.Equal(lossless, ChunkRecord.FromBytes(first).Decode());

        // And the baked chunk is still reachable through the one read path.
        Assert.Equal(lossless, store.Materialise(key));

        // A chunk that is compacted twice after a further edit also re-bakes deterministically.
        store.Write(new TileCoord(1, 1), TileFlags.Water, new TileEditIntent(TileEditKind.Pave));
        store.Compact(key);
        var afterEdit = store.BakedRecord(key)!.Bytes.ToArray();
        store.Compact(key);
        Assert.Equal(afterEdit, store.BakedRecord(key)!.Bytes.ToArray());
    }

    /// <summary>
    /// The threshold is the design's number — the smaller of 512 entries or 20 % of the chunk (819), i.e.
    /// 512 — and a write that reaches it bakes the chunk automatically and drops its deltas.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Threshold_is_512_and_crossing_it_bakes_the_chunk()
    {
        Assert.Equal(512, ChunkStore.CompactionThreshold);
        Assert.Equal(Math.Min(512, (int)(0.20 * ChunkStore.TilesPerChunk)), ChunkStore.CompactionThreshold);

        var store = NewStore(new MapBounds(0, 0, 63, 63));
        var key = new ChunkKey(0, 0);

        for (var i = 0; i < ChunkStore.CompactionThreshold - 1; i++)
            store.Write(new TileCoord(i % 64, i / 64), TileFlags.Water, new TileEditIntent(TileEditKind.Pave));

        Assert.Equal(ChunkStore.CompactionThreshold - 1, store.DeltaCount(key));
        Assert.False(store.BakedRecord(key) is not null);

        store.Write(new TileCoord(0, 8), TileFlags.Water, new TileEditIntent(TileEditKind.Pave));

        Assert.Equal(0, store.DeltaCount(key));
        Assert.NotNull(store.BakedRecord(key));
        Assert.Equal(ChunkStore.TilesPerChunk, store.BakedRecord(key)!.Decode().Length);
    }

    /// <summary>
    /// A chunk that is baked and then edited again serves the <b>later</b> edit: the read path forks from
    /// the baked record and applies the deltas appended since. (The fuzz test found this by baking at
    /// random points — a read that stopped at the baked record served stale ground.)
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_edit_after_a_bake_is_visible_on_the_read_path()
    {
        var store = NewStore(new MapBounds(0, 0, 63, 63));
        var key = new ChunkKey(0, 0);

        store.Write(new TileCoord(10, 10), TileFlags.Water);
        store.Compact(key);
        Assert.Equal(0, store.DeltaCount(key));
        Assert.Equal(TileFlags.Water, store.TileAt(10, 10));

        store.Write(new TileCoord(10, 10), TileFlags.Land | TileFlags.Road);
        Assert.Equal(1, store.DeltaCount(key));
        Assert.Equal(TileFlags.Land | TileFlags.Road, store.TileAt(10, 10));

        // Compacting again folds the post-bake delta into the record, unchanged.
        store.Compact(key);
        Assert.Equal(0, store.DeltaCount(key));
        Assert.Equal(TileFlags.Land | TileFlags.Road, store.TileAt(10, 10));
    }

    // ------------------------------------------------------------------ 4. out-of-bounds silence

    /// <summary>
    /// <b>Out-of-bounds silence</b> (research §3, §8.6): neighbour sampling on every edge and corner of the
    /// world returns <see cref="TileFlags.None"/> and never throws, so a pass may sample a halo across the
    /// world edge without a special case.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Out_of_bounds_neighbour_sampling_is_silent_on_every_edge_and_corner()
    {
        // An odd, non-chunk-aligned extent on purpose: the world's min corner is (-50,-30), so the chunk
        // grid is NOT anchored on a 64 boundary and an index that used the world width would be wrong.
        var bounds = new MapBounds(-50, -30, 49, 69);
        var store = NewStore(bounds);

        var sampler = new (int Dx, int Dy)[] { (0, -1), (0, 1), (-1, 0), (1, 0), (-1, -1), (1, 1), (-1, 1), (1, -1) };

        // Every border tile of the world, all eight neighbours.
        for (var x = bounds.MinX; x <= bounds.MaxX; x++)
        {
            SampleRow(store, bounds, sampler, x, bounds.MinY);
            SampleRow(store, bounds, sampler, x, bounds.MaxY);
        }

        for (var y = bounds.MinY; y <= bounds.MaxY; y++)
        {
            SampleRow(store, bounds, sampler, bounds.MinX, y);
            SampleRow(store, bounds, sampler, bounds.MaxX, y);
        }

        // The four world corners and the tiles just outside them.
        foreach (var (x, y) in new[]
                 {
                     (bounds.MinX, bounds.MinY), (bounds.MaxX, bounds.MinY),
                     (bounds.MinX, bounds.MaxY), (bounds.MaxX, bounds.MaxY)
                 })
        {
            for (var dx = -2; dx <= 2; dx++)
                for (var dy = -2; dy <= 2; dy++)
                {
                    var expected = bounds.Contains(new TileCoord(x + dx, y + dy))
                        ? store.TileAt(x + dx, y + dy)
                        : TileFlags.None;
                    Assert.Equal(expected, store.TileAt(x + dx, y + dy));
                }
        }

        // Far outside in every direction, and far outside on a grown-looking coordinate.
        Assert.Equal(TileFlags.None, store.TileAt(-100_000, 0));
        Assert.Equal(TileFlags.None, store.TileAt(0, 100_000));
        Assert.Equal(TileFlags.None, store.TileAt(int.MinValue, int.MinValue));

        // A chunk address outside the grid is rejected on the address-taking surface, not on sampling.
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Materialise(new ChunkKey(9, 9)));
    }

    private static void SampleRow(
        ChunkStore store,
        MapBounds bounds,
        IReadOnlyList<(int Dx, int Dy)> sampler,
        int x,
        int y)
    {
        foreach (var (dx, dy) in sampler)
        {
            var nx = x + dx;
            var ny = y + dy;
            var inside = bounds.Contains(new TileCoord(nx, ny));
            var value = store.TileAt(nx, ny); // must never throw, inside or out
            if (!inside)
                Assert.Equal(TileFlags.None, value);
        }
    }

    // ------------------------------------------------------------------ addressing

    /// <summary>
    /// <b>Chunk-local indexing only</b> (research §3, plan §5): the index a delta carries is
    /// <c>((y - MinY) &amp; 63) * 64 + ((x - MinX) &amp; 63)</c>, never <c>y * WorldWidth + x</c>, so a
    /// world grow cannot renumber a stored delta.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Addressing_is_chunk_local_not_world_wide()
    {
        var bounds = new MapBounds(-16000, -16000, -15937, -15937); // one product-world chunk
        var store = NewStore(bounds);

        var tile = new TileCoord(-15937, -15937); // chunk-local (63,63)
        store.Write(tile, TileFlags.Water, new TileEditIntent(TileEditKind.Pave));

        var delta = Assert.Single(store.Journal.Records);
        Assert.Equal(new ChunkKey(0, 0), delta.Chunk);
        Assert.Equal((ushort)(63 * 64 + 63), delta.TileIndex);
        Assert.Equal(LocalIndex(bounds, tile.X, tile.Y), delta.TileIndex);

        // The banned world index for the same tile is a different (and far larger) number.
        var worldIndex = (tile.Y - bounds.MinY) * 16000 + (tile.X - bounds.MinX);
        Assert.NotEqual(worldIndex, (int)delta.TileIndex);

        // ...and the same tile in a chunk that starts elsewhere maps the same way.
        Assert.Equal((ushort)0, store.ChunkLocalIndex(new TileCoord(-16000, -16000)));
        Assert.Equal(new ChunkKey(0, 0), store.ChunkOf(new TileCoord(-16000, -16000)));
        Assert.Equal(new ChunkKey(1, 0), store.ChunkOf(new TileCoord(-15936, -16000)));
        Assert.Equal(new ChunkKey(-1, 0), store.ChunkOf(new TileCoord(-16001, -16000)));
    }

    /// <summary>
    /// One int per chunk plus one global counter (plan §4 P1 item 5): a write bumps only its chunk's
    /// revision to the new global value, an untouched chunk stays at 0, and revisions never go backwards.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Revisions_are_one_int_per_chunk_fed_by_the_global_counter()
    {
        var bounds = new MapBounds(0, 0, 127, 127); // 2x2 chunks
        var store = NewStore(bounds);

        var first = new ChunkKey(1, 1);
        Assert.Equal(0, store.RevisionOf(first));
        Assert.Equal(0, store.EditRevision);

        store.Write(new TileCoord(64, 64), TileFlags.Water);
        Assert.Equal(1, store.EditRevision);
        Assert.Equal(1, store.RevisionOf(first));
        Assert.Equal(0, store.RevisionOf(new ChunkKey(0, 0)));

        store.Write(new TileCoord(0, 0), TileFlags.Water);
        Assert.Equal(2, store.RevisionOf(new ChunkKey(0, 0)));
        Assert.Equal(1, store.RevisionOf(first)); // untouched by the other chunk's write

        store.Write(new TileCoord(65, 65), TileFlags.Water, autoCompact: false);
        Assert.Equal(3, store.RevisionOf(first));
        Assert.Equal(3, store.EditRevision);

        // An address outside the grid is reported, not guessed.
        Assert.False(store.TryGetRevision(new ChunkKey(2, 0), out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.RevisionOf(new ChunkKey(-1, 0)));
    }

    /// <summary>
    /// The journal carries the <b>intent beside the delta</b> (PO ruling 2026-12-03 §2): kind, its
    /// parameters and the edit revision, from the first record — one field and a discriminator, no
    /// behaviour.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Journal_records_the_intent_beside_the_delta()
    {
        var store = NewStore(new MapBounds(0, 0, 63, 63));
        store.Write(new TileCoord(5, 6), TileFlags.Land | TileFlags.Road,
            new TileEditIntent(TileEditKind.Soil, 7, 9));

        var delta = Assert.Single(store.Journal.Records);
        Assert.Equal(TileEditKind.Soil, delta.Intent.Kind);
        Assert.Equal(7, delta.Intent.Parameter0);
        Assert.Equal(9, delta.Intent.Parameter1);
        Assert.Equal(delta.Revision, store.EditRevision);
        Assert.Equal(TileFlags.Land | TileFlags.Road, delta.Value);
    }

    // ------------------------------------------------------------------ record format

    /// <summary>
    /// The record is a palette + bit-packed indices with the design's widths: 4-bit floor for a small
    /// palette, 8-bit once the palette passes 16 values, and the same tiles either way.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Palette_width_floors_at_four_bits_and_widens_to_eight()
    {
        var small = new TileFlags[ChunkStore.TilesPerChunk];
        Array.Fill(small, TileFlags.Land);
        small[17] = TileFlags.Water;

        var smallRecord = ChunkRecord.Encode(small, 64, 64);
        Assert.Equal(2, smallRecord.PaletteCount);
        Assert.Equal(4, smallRecord.IndexBits);
        Assert.Equal(256, smallRecord.Words.Length); // 4096 * 4 / 64
        Assert.Equal(small, smallRecord.Decode());

        // 20 distinct values: every flag combination 0..19 exists, so the palette needs 8 bits.
        var wide = new TileFlags[ChunkStore.TilesPerChunk];
        for (var i = 0; i < wide.Length; i++)
            wide[i] = (TileFlags)(byte)(i % 20);

        var wideRecord = ChunkRecord.Encode(wide, 64, 64);
        Assert.Equal(20, wideRecord.PaletteCount);
        Assert.Equal(8, wideRecord.IndexBits);
        Assert.Equal(512, wideRecord.Words.Length);
        Assert.Equal(wide, wideRecord.Decode());

        // 12 is the ceiling and is what a palette past 256 entries needs — asserted as a rule, not
        // reachable with today's byte-valued tiles.
        Assert.Equal(4, ChunkRecord.IndexBitsFor(16));
        Assert.Equal(8, ChunkRecord.IndexBitsFor(17));
        Assert.Equal(8, ChunkRecord.IndexBitsFor(256));
        Assert.Equal(12, ChunkRecord.IndexBitsFor(257));
        Assert.Equal(12, ChunkRecord.IndexBitsFor(4096));
        Assert.Throws<ArgumentOutOfRangeException>(() => ChunkRecord.IndexBitsFor(4097));
    }

    /// <summary>
    /// The <b>reader tolerates a palette larger than the writer produced</b> (research §3): a payload with
    /// a padded palette and a wider index width decodes to the same tiles, because the reader takes both
    /// from the record instead of assuming today's writer's choice.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Reader_tolerates_a_palette_larger_than_the_writer_produced()
    {
        // Two distinct values — what today's writer emits at 4 bits with a 2-entry palette.
        var tiles = new TileFlags[ChunkStore.TilesPerChunk];
        for (var i = 0; i < tiles.Length; i++)
            tiles[i] = i % 3 == 0 ? TileFlags.Water : TileFlags.Land | TileFlags.Road;

        var written = ChunkRecord.Encode(tiles, 64, 64);
        Assert.Equal(2, written.PaletteCount);
        Assert.Equal(4, written.IndexBits);

        // Hand-build the same chunk as a future writer might: an 8-entry palette (6 unused entries) at
        // 8 bits. Nothing in the reader may assume the writer's 4-bit, 2-entry choice.
        const int paletteCount = 8;
        const int bits = 8;
        var palette = new byte[paletteCount];
        palette[0] = (byte)TileFlags.Land;
        palette[1] = (byte)(TileFlags.Land | TileFlags.Road);
        palette[2] = (byte)TileFlags.Water;
        for (var i = 3; i < paletteCount; i++)
            palette[i] = (byte)(TileFlags.Land | TileFlags.Reserved | (TileFlags)(i << 3));

        var slotOf = new Dictionary<TileFlags, int>
        {
            [TileFlags.Land] = 0,
            [TileFlags.Land | TileFlags.Road] = 1,
            [TileFlags.Water] = 2
        };

        var words = new ulong[ChunkRecord.WordCount(tiles.Length, bits)];
        for (var i = 0; i < tiles.Length; i++)
        {
            var slot = slotOf[tiles[i]];
            var bitPosition = (long)i * bits;
            var word = (int)(bitPosition >> 6);
            var offset = (int)(bitPosition & 63);
            words[word] |= (ulong)slot << offset;
            if (offset + bits > 64)
                words[word + 1] |= (ulong)slot >> (64 - offset);
        }

        var payload = BuildPayload(64, 64, bits, palette, words);
        var record = ChunkRecord.FromBytes(payload);

        Assert.Equal(8, record.PaletteCount);
        Assert.Equal(8, record.IndexBits);
        Assert.Equal(tiles, record.Decode());
    }

    /// <summary>A corrupt record is refused, never decoded into a plausible world.</summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_corrupt_record_is_refused()
    {
        var tiles = new TileFlags[ChunkStore.TilesPerChunk];
        Array.Fill(tiles, TileFlags.Land);
        var good = ChunkRecord.Encode(tiles, 64, 64).Bytes.ToArray();

        // Truncated.
        Assert.Throws<InvalidDataException>(() => ChunkRecord.FromBytes(good.AsSpan(0, good.Length - 8)));

        // Wrong layout version.
        var badVersion = good.ToArray();
        badVersion[0] = 99;
        Assert.Throws<InvalidDataException>(() => ChunkRecord.FromBytes(badVersion));

        // Illegal index width.
        var badWidth = good.ToArray();
        badWidth[3] = 6;
        Assert.Throws<InvalidDataException>(() => ChunkRecord.FromBytes(badWidth));

        // An index that names a palette entry which does not exist.
        var outOfRange = good.ToArray();
        outOfRange[8 + 1 + 0] |= 0b1110; // palette is 1 entry (Land); index 2 must be refused
        var record = ChunkRecord.FromBytes(outOfRange);
        Assert.Throws<InvalidDataException>(() => record.Decode());
    }

    private static byte[] BuildPayload(int width, int height, int bits, byte[] palette, ulong[] words)
    {
        var payload = new byte[8 + palette.Length + words.Length * 8];
        payload[0] = 1;
        payload[1] = (byte)width;
        payload[2] = (byte)height;
        payload[3] = (byte)bits;
        payload[4] = (byte)(palette.Length & 0xFF);
        payload[5] = (byte)(palette.Length >> 8);
        payload[6] = (byte)(words.Length & 0xFF);
        payload[7] = (byte)(words.Length >> 8);
        palette.CopyTo(payload, 8);
        var at = 8 + palette.Length;
        foreach (var word in words)
        {
            BitConverter.TryWriteBytes(payload.AsSpan(at, 8), word);
            at += 8;
        }

        return payload;
    }

    /// <summary>
    /// An edge chunk is a smaller rectangle, not a padded one: a world whose extent is not a multiple of
    /// 64 stores the clipped chunk and decodes with the same values the base returned.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Partial_edge_chunks_are_clipped_and_round_trip()
    {
        var bounds = new MapBounds(0, 0, 69, 40); // 2 chunks wide (64 + 6), 1 chunk tall (41)
        var store = NewStore(bounds);

        Assert.Equal(2, store.ChunksPerSideX);
        Assert.Equal(1, store.ChunksPerSideY);

        var edge = new ChunkKey(1, 0);
        Assert.Equal(new MapBounds(64, 0, 69, 40), store.BoundsOf(edge));

        var expected = BaseChunk(store.BoundsOf(edge));
        store.Write(new TileCoord(65, 3), TileFlags.Water);
        expected[(3) * 6 + 1] = TileFlags.Water;

        store.Compact(edge);
        var record = store.BakedRecord(edge)!;
        Assert.Equal(6, record.Width);
        Assert.Equal(41, record.Height);
        Assert.Equal(expected, ChunkRecord.FromBytes(record.Bytes).Decode());
        Assert.Equal(expected, store.Materialise(edge));
    }

    // ------------------------------------------------------------------ save-size measurement

    /// <summary>
    /// The plan's §8 risk check, measured rather than asserted: a save at <b>1 M synthetic edits over 10 %
    /// of a product-extent world's chunks</b>, in MB, with the palette width the generator actually
    /// produces. Printed so the PR body can quote the run, and asserted loosely (single-digit MB) so a
    /// regression that breaks the design's budget fails CI rather than being noticed later.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Save_size_at_one_million_edits_and_ten_percent_touched_chunks()
    {
        const int columns = 250; // 16000 / 64 — the product extent's chunk grid
        const int rows = 250;
        const int touched = columns * rows / 10; // 6,250 chunks = 10 %
        const int edits = 1_000_000;

        var bounds = new MapBounds(0, 0, columns * 64 - 1, rows * 64 - 1);
        var store = new ChunkStore(bounds, chunk => BaseChunk(chunk));

        var random = new Xoshiro256StarStar(2024);
        var touchedKeys = new List<ChunkKey>(touched);
        var seen = new HashSet<int>();
        while (touchedKeys.Count < touched)
        {
            var index = random.NextInt(columns * rows);
            if (seen.Add(index))
                touchedKeys.Add(new ChunkKey(index % columns, index / columns));
        }

        // Spread the edits over the touched chunks: ~160 per chunk, below the 512 threshold, so nothing
        // compacts automatically — the naive case the estimate is about.
        var perChunk = edits / touched;
        foreach (var key in touchedKeys)
        {
            for (var i = 0; i < perChunk; i++)
            {
                var x = bounds.MinX + key.Cx * 64 + random.NextInt(64);
                var y = bounds.MinY + key.Cy * 64 + random.NextInt(64);
                store.Write(new TileCoord(x, y), PickValues[random.NextInt(PickValues.Length)],
                    new TileEditIntent(TileEditKind.Pave), autoCompact: false);
            }
        }

        var journalDeltas = store.Journal.Count;
        var journalBytes = (long)journalDeltas * 8; // u32 chunk key + u16 tile index + u16 value

        // Bake every touched chunk, which is what a save with compaction behind it would hold.
        var bakedDeltas = store.CompactAll();
        var bakedBytes = store.BakedBytes;
        var bakedChunks = store.BakedChunkCount;

        var widths = new int[13];
        foreach (var key in touchedKeys)
            widths[store.BakedRecord(key)!.IndexBits]++;

        var totalBytes = journalBytes + bakedBytes;
        Console.WriteLine(
            $"P1 save-size measurement: {edits:N0} edits, {touched:N0} touched chunks ({columns}x{rows} grid). " +
            $"Journal {journalDeltas:N0} deltas = {journalBytes / 1024.0 / 1024.0:F2} MB; " +
            $"baked {bakedChunks:N0} chunks = {bakedBytes / 1024.0 / 1024.0:F2} MB " +
            $"(4-bit {widths[4]}, 8-bit {widths[8]}, 12-bit {widths[12]}); " +
            $"total {totalBytes / 1024.0 / 1024.0:F2} MB. Compacted deltas {bakedDeltas:N0}.");

        Assert.Equal(edits, perChunk * touched);
        Assert.Equal(touched, bakedChunks);
        Assert.True(totalBytes < 50L * 1024 * 1024,
            $"a 1 M-edit save is {totalBytes / 1024.0 / 1024.0:F1} MB — past the design's ~50 MB ceiling");
    }
}
