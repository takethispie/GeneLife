using Genelife.Api.Services;
using Genelife.Map;
using Genelife.Map.Store;
using Genelife.Map.Store.Commands;

namespace Genelife.UnitTests.Map.Store;

/// <summary>
/// P3's acceptance gate for the terrain <b>mutation command layer</b>
/// (<c>docs/plans/worldgen-rewrite/README.md</c> §4, design
/// <c>docs/research/grid-map-mutation.md</c> §5 "Command" and §8):
///
/// <list type="number">
/// <item><description>a rejected command appends <b>nothing</b> — journal length, every chunk revision and
/// <see cref="ChunkStore.EditRevision"/> are unchanged, for a bad value (water), an out-of-world rect, a
/// building-occupied tile and an over-cap rect;</description></item>
/// <item><description>an accepted command is coherent end to end — the versions diff names exactly the
/// touched chunks, the materialised chunk carries the new tiles AND the bumped revision, and the spec
/// hash never moves;</description></item>
/// <item><description>the edit survives a materialise round trip, with and without compaction, and a fuzz
/// test that interleaves commands and compactions stays bit-identical against an independent oracle;</description></item>
/// <item><description>out-of-bounds silence still holds on every edge and corner;</description></item>
/// <item><description>the value domain is exactly three ground covers — every one of the 256 tile values is
/// either accepted or refused <i>by name</i>, so breaking the check turns this red.</description></item>
/// </list>
/// </summary>
public class TerrainEditCommandTests
{
    private const int Width = 160;
    private const int Height = 160;
    private const string SpecHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static readonly MapBounds Bounds = new(-Width / 2, -Height / 2, Width / 2 - 1, Height / 2 - 1);

    /// <summary>The base value of one tile — the same pure function <see cref="BaseChunk"/> renders.</summary>
    private static TileFlags BaseAt(int x, int y)
    {
        var hash = unchecked((uint)((x * 73856093) ^ (y * 19349663)));
        return (hash % 9) switch
        {
            0 => TileFlags.Water,
            1 => TileFlags.Land | TileFlags.Road,
            _ => TileFlags.Land
        };
    }

    private static TileFlags[] BaseChunk(MapBounds chunk)
    {
        var tiles = new TileFlags[chunk.Area];
        var index = 0;
        for (var y = chunk.MinY; y <= chunk.MaxY; y++)
        {
            for (var x = chunk.MinX; x <= chunk.MaxX; x++)
                tiles[index++] = BaseAt(x, y);
        }

        return tiles;
    }

    /// <summary>How many tiles of <paramref name="rect"/> a paint would actually change on a fresh world.</summary>
    private static int ExpectedChanged(MapBounds rect, TileFlags value)
    {
        var changed = 0;
        for (var y = rect.MinY; y <= rect.MaxY; y++)
        {
            for (var x = rect.MinX; x <= rect.MaxX; x++)
            {
                if (BaseAt(x, y) != value)
                    changed++;
            }
        }

        return changed;
    }

    /// <summary>The first tile of <paramref name="rect"/> whose base is not <paramref name="value"/>.</summary>
    private static TileCoord FirstTileNot(MapBounds rect, TileFlags value)
    {
        for (var y = rect.MinY; y <= rect.MaxY; y++)
        {
            for (var x = rect.MinX; x <= rect.MaxX; x++)
            {
                if (BaseAt(x, y) != value)
                    return new TileCoord(x, y);
            }
        }

        throw new InvalidOperationException($"every tile of {rect} is already {value}");
    }

    private static ChunkStore NewStore() => new(Bounds, BaseChunk);

    private static TerrainEditService NewService(ChunkStore store, IOccupancyLayer? occupancy = null) =>
        new(store, occupancy);

    /// <summary>A world map whose occupancy layer answers from a handful of claimed tiles.</summary>
    private sealed class FakeOccupancy : IOccupancyLayer
    {
        private readonly HashSet<TileCoord> claimed;

        public FakeOccupancy(params TileCoord[] claimed) => this.claimed = new HashSet<TileCoord>(claimed);

        public bool TryFindOccupiedTile(MapBounds rect, out TileCoord tile)
        {
            foreach (var claimedTile in claimed)
            {
                if (!rect.Contains(claimedTile))
                    continue;

                tile = claimedTile;
                return true;
            }

            tile = default;
            return false;
        }
    }

    private static long Snapshot(ChunkStore store)
    {
        // The world-wide "nothing was appended" fingerprint: journal length, one revision per chunk and
        // the global edit revision.
        long fingerprint = store.Journal.Count * 31L + store.EditRevision;
        for (var cy = 0; cy < store.ChunksPerSideY; cy++)
        {
            for (var cx = 0; cx < store.ChunksPerSideX; cx++)
                fingerprint = fingerprint * 31L + store.RevisionOf(new ChunkKey(cx, cy));
        }

        return fingerprint;
    }

    // ------------------------------------------------------------------ refusals append nothing

    /// <summary>
    /// The card's first acceptance: for each of the four bad commands, the journal length, every chunk
    /// revision and <see cref="ChunkStore.EditRevision"/> are unchanged after the call.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_rejected_command_appends_nothing()
    {
        var cases = new (string Name, Func<TerrainEditService, TerrainEditResult> Run, TerrainEditRefusalCode Code)[]
        {
            (
                "water value",
                service => service.Apply(TerrainEditCommand.PaintGround(
                    new MapBounds(0, 0, 3, 3), TileFlags.Water)),
                TerrainEditRefusalCode.NotGroundCover
            ),
            (
                "out-of-world rect",
                service => service.Apply(TerrainEditCommand.PaintGround(
                    new MapBounds(Bounds.MaxX - 1, 0, Bounds.MaxX + 8, 7), TileFlags.Land)),
                TerrainEditRefusalCode.OutOfBounds
            ),
            (
                "building-occupied tile",
                service => service.Apply(TerrainEditCommand.PaintGround(
                    new MapBounds(-62, -62, -58, -58), TileFlags.Land)),
                TerrainEditRefusalCode.Occupied
            ),
            (
                "over-cap rect",
                service => service.Apply(TerrainEditCommand.PaintGround(
                    new MapBounds(0, 0, 70, 70), TileFlags.Land)),
                TerrainEditRefusalCode.AreaTooLarge
            )
        };

        foreach (var (name, run, expectedCode) in cases)
        {
            var store = NewStore();
            var occupancy = new FakeOccupancy(new TileCoord(-60, -60));
            var service = NewService(store, occupancy);
            var before = Snapshot(store);

            var result = run(service);

            Assert.False(result.Accepted, $"{name} must be refused");
            Assert.NotNull(result.Refusal);
            Assert.Equal(expectedCode, result.Refusal!.Code);
            Assert.False(string.IsNullOrWhiteSpace(result.Refusal.Message), $"{name} must carry a message");
            Assert.Equal(0, result.TilesChanged);
            Assert.Equal(0, result.ChunksTouched);
            Assert.Equal(0, store.EditRevision);
            Assert.Equal(before, Snapshot(store));

            // And the refusal named what stopped it: a tile, or the offending count.
            Assert.True(result.Refusal.Tile is not null || result.Refusal.Count is not null,
                $"{name} must name the offending tile or count");
        }
    }

    /// <summary>
    /// The value domain is exactly three ground covers. Every one of the 256 tile values is either
    /// accepted (<c>Land</c>, <c>Road</c>, <c>Land|Road</c>) or refused by name and with a message — so
    /// deleting the ground-cover check makes <see cref="A_rejected_command_appends_nothing"/> and this
    /// test fail together.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Every_tile_value_is_either_a_ground_cover_or_refused_by_name()
    {
        var allowed = new HashSet<TileFlags>
        {
            TileFlags.Land,
            TileFlags.Road,
            TileFlags.Land | TileFlags.Road
        };

        var acceptance = 0;
        var refusals = 0;

        for (var raw = 0; raw < 256; raw++)
        {
            var value = (TileFlags)(byte)raw;
            var store = NewStore();
            var service = NewService(store);
            var result = service.Apply(TerrainEditCommand.PaintGround(new MapBounds(0, 0, 0, 0), value));

            if (allowed.Contains(value))
            {
                acceptance++;
                Assert.True(result.Accepted, $"'{TerrainGroundCover.RejectionFamily(value)}' must be a ground cover");
                Assert.Null(result.Refusal);
                continue;
            }

            refusals++;
            Assert.False(result.Accepted, $"tile value {raw} must be refused");
            Assert.Equal(TerrainEditRefusalCode.NotGroundCover, result.Refusal!.Code);
            Assert.Contains(TerrainGroundCover.RejectionFamily(value), result.Refusal.Message);
            Assert.Equal(0, store.EditRevision);
            Assert.Equal(0, store.Journal.Count);
        }

        Assert.Equal(3, acceptance);
        Assert.Equal(253, refusals);

        // The ruling's own control: water and the overlays are refused by NAME.
        Assert.Equal("Water", TerrainGroundCover.RejectionFamily(TileFlags.Water));
        Assert.Equal("Water", TerrainGroundCover.RejectionFamily(TileFlags.Land | TileFlags.Water));
        Assert.Equal("Occupied", TerrainGroundCover.RejectionFamily(TileFlags.Occupied));
        Assert.Equal("Reserved", TerrainGroundCover.RejectionFamily(TileFlags.Reserved));
        Assert.Equal("None", TerrainGroundCover.RejectionFamily(TileFlags.None));
    }

    /// <summary>
    /// Water is world-owned and the refusal must say so, not just "bad value" — the PO ruling is enforced
    /// in the command, so the message is part of the contract the caller reads.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_water_value_is_refused_by_name_and_explains_why()
    {
        var store = NewStore();
        var service = NewService(store);

        var result = service.Apply(TerrainEditCommand.PaintGround(new MapBounds(0, 0, 2, 2), TileFlags.Water));

        Assert.False(result.Accepted);
        Assert.Equal(TerrainEditRefusalCode.NotGroundCover, result.Refusal!.Code);
        Assert.Contains("Water", result.Refusal.Message);
        Assert.Contains("world-owned", result.Refusal.Message);
        Assert.Equal(0, store.Journal.Count);
    }

    /// <summary>
    /// An inverted rectangle is its own refusal (<c>invalid-rect</c>), distinct from "outside the world",
    /// and appends nothing.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_inverted_rect_is_refused_as_invalid_rect()
    {
        var store = NewStore();
        var service = NewService(store);

        var result = service.Apply(TerrainEditCommand.PaintGround(new MapBounds(8, 0, 4, 4), TileFlags.Land));

        Assert.False(result.Accepted);
        Assert.Equal(TerrainEditRefusalCode.InvalidRect, result.Refusal!.Code);
        Assert.Equal(0, store.Journal.Count);
        Assert.Equal(0, store.EditRevision);
    }

    /// <summary>
    /// The area cap is stated and enforced: one command paints at most 64×64 = 4 096 tiles = one chunk.
    /// Exactly-at-cap is accepted.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_area_cap_is_one_chunk()
    {
        Assert.Equal(ChunkStore.TilesPerChunk, TerrainEditService.MaxTilesPerCommand);
        Assert.Equal(4096, TerrainEditService.MaxTilesPerCommand);

        var overStore = NewStore();
        var over = NewService(overStore);
        var overRect = new MapBounds(0, 0, 70, 70); // 71 x 71 = 5041, inside the 160-wide world
        var refused = over.Apply(TerrainEditCommand.PaintGround(overRect, TileFlags.Road));

        Assert.False(refused.Accepted);
        Assert.Equal(TerrainEditRefusalCode.AreaTooLarge, refused.Refusal!.Code);
        Assert.Equal(71 * 71, refused.Refusal.Count);
        Assert.Equal(0, overStore.Journal.Count);

        var atCap = NewService(NewStore());
        var accepted = atCap.Apply(TerrainEditCommand.PaintGround(
            new MapBounds(0, 0, ChunkStore.ChunkSize - 1, ChunkStore.ChunkSize - 1), TileFlags.Road)); // 64 x 64

        Assert.True(accepted.Accepted);
        Assert.InRange(accepted.TilesChanged, 1, TerrainEditService.MaxTilesPerCommand);
    }

    // ------------------------------------------------------------------ accepted command coherence

    /// <summary>
    /// The card's second acceptance, at the store's own wire half: after a valid paint, the versions diff
    /// since the previous revision names <b>exactly</b> the touched chunks (no more, no fewer), the
    /// materialised chunk carries the new tiles AND the bumped revision, and the spec hash is unchanged.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_accepted_command_is_coherent_end_to_end()
    {
        var store = NewStore();
        var service = NewService(store);

        // Move the world off revision 0 so `since` asks for a diff rather than the dense grid.
        var seed = service.Apply(TerrainEditCommand.PaintGround(new MapBounds(0, 0, 0, 0), TileFlags.Road));
        Assert.True(seed.Accepted);
        var previous = store.EditRevision;
        Assert.True(previous > 0);

        // Paint a 3x3 that sits inside one chunk, away from the seed tile.
        var painted = new MapBounds(40, 40, 42, 42);
        var expectedChanged = ExpectedChanged(painted, TileFlags.Land | TileFlags.Road);
        Assert.InRange(expectedChanged, 1, 9);

        var result = service.Apply(TerrainEditCommand.PaintGround(painted, TileFlags.Land | TileFlags.Road));

        Assert.True(result.Accepted);
        Assert.Null(result.Refusal);
        Assert.Equal(expectedChanged, result.TilesChanged);
        Assert.Equal(1, result.ChunksTouched);
        Assert.Equal(1, result.Chunks.Count);
        Assert.True(result.EditRevision > previous);

        // The versions diff names exactly the touched chunk.
        var touched = result.Chunks[0];
        var versions = MapChunkVersionGrid.Build(
            store, SpecHash, layoutVersion: 3, 0, 0, store.ChunksPerSideX - 1, store.ChunksPerSideY - 1, previous);

        Assert.Equal(SpecHash, versions.SpecHash);
        Assert.Equal(3, versions.LayoutVersion);
        Assert.Equal(store.EditRevision, versions.Now);
        Assert.False(versions.Unchanged);
        Assert.NotNull(versions.Changed);
        Assert.Single(versions.Changed!);
        Assert.Equal(touched.Cx, versions.Changed![0][0]);
        Assert.Equal(touched.Cy, versions.Changed![0][1]);
        Assert.Equal(store.RevisionOf(touched), versions.Changed![0][2]);

        // The chunk's materialised tiles carry the paint and its revision is the bumped one.
        var chunkBounds = store.BoundsOf(touched);
        var tiles = store.Materialise(touched);
        for (var y = painted.MinY; y <= painted.MaxY; y++)
        {
            for (var x = painted.MinX; x <= painted.MaxX; x++)
            {
                var index = (y - chunkBounds.MinY) * chunkBounds.Width + (x - chunkBounds.MinX);
                Assert.Equal(TileFlags.Land | TileFlags.Road, tiles[index]);
            }
        }

        Assert.Equal(store.EditRevision, store.RevisionOf(touched));

        // specHash is a property of the spec, never of the edits: it did not move.
        Assert.Equal(SpecHash, versions.SpecHash);

        // The omitted-since form is still the dense grid and agrees with the store.
        var dense = MapChunkVersionGrid.Build(
            store, SpecHash, 3, 0, 0, store.ChunksPerSideX - 1, store.ChunksPerSideY - 1, since: null);
        Assert.NotNull(dense.Grid);
        Assert.Equal(store.RevisionOf(touched), dense.Grid![touched.Cy][touched.Cx]);
    }

    /// <summary>
    /// <b>Only changed tiles are appended.</b> A repaint of a value already in place is an accepted no-op
    /// that moves no revision — so a client polling the versions endpoint is not woken by a command that
    /// changed nothing.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_repaint_of_the_same_value_appends_nothing()
    {
        var store = NewStore();
        var service = NewService(store);

        var first = service.Apply(TerrainEditCommand.PaintGround(new MapBounds(4, 4, 8, 8), TileFlags.Road));
        Assert.True(first.Accepted);
        Assert.Equal(ExpectedChanged(new MapBounds(4, 4, 8, 8), TileFlags.Road), first.TilesChanged);
        Assert.True(first.TilesChanged > 0);

        var journalAfterFirst = store.Journal.Count;
        var revisionAfterFirst = store.EditRevision;

        var second = service.Apply(TerrainEditCommand.PaintGround(new MapBounds(4, 4, 8, 8), TileFlags.Road));

        Assert.True(second.Accepted);
        Assert.Equal(0, second.TilesChanged);
        Assert.Equal(0, second.ChunksTouched);
        Assert.Equal(journalAfterFirst, store.Journal.Count);
        Assert.Equal(revisionAfterFirst, store.EditRevision);
    }

    /// <summary>
    /// The recorded intent is the value object's own — pave for a road surface, soil for bare land, with
    /// the painted value in the opaque parameter — and it rides the appended deltas. The undo mechanism
    /// is deliberately not built; the record is.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Every_delta_records_the_command_intent()
    {
        var store = NewStore();
        var service = NewService(store);

        var pave = TerrainEditCommand.PaintGround(new MapBounds(20, 20, 21, 21), TileFlags.Land | TileFlags.Road);
        Assert.Equal(TileEditKind.Pave, pave.Intent.Kind);
        Assert.Equal((short)(byte)(TileFlags.Land | TileFlags.Road), pave.Intent.Parameter0);

        var soilTile = FirstTileNot(new MapBounds(30, 30, 40, 40), TileFlags.Land);
        var soil = TerrainEditCommand.PaintGround(
            new MapBounds(soilTile.X, soilTile.Y, soilTile.X, soilTile.Y), TileFlags.Land);
        Assert.Equal(TileEditKind.Soil, soil.Intent.Kind);

        service.Apply(pave);
        service.Apply(soil);

        var chunk = store.ChunkOf(new TileCoord(20, 20));
        var deltas = store.Journal.ForChunk(chunk).Concat(store.Journal.ForChunk(store.ChunkOf(soilTile))).ToList();
        Assert.NotEmpty(deltas);
        Assert.All(deltas, delta => Assert.NotEqual(TileEditKind.None, delta.Intent.Kind));
        Assert.Contains(deltas, delta => delta.Intent.Kind == TileEditKind.Pave);
        Assert.Contains(deltas, delta => delta.Intent.Kind == TileEditKind.Soil);
    }

    // ------------------------------------------------------------------ materialise round trips

    /// <summary>
    /// The edit survives a materialise round trip <b>with and without compaction</b>: reading the chunk
    /// returns the painted tiles before a bake, after a bake, and after a second (idempotent) bake.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_edit_survives_a_materialise_round_trip_with_and_without_compaction()
    {
        var store = NewStore();
        var service = NewService(store);

        var painted = new MapBounds(-12, 5, -4, 13);
        Assert.True(service.Apply(TerrainEditCommand.PaintGround(painted, TileFlags.Land | TileFlags.Road)).Accepted);

        var chunk = store.ChunkOf(new TileCoord(-8, 8));
        Assert.Equal(TileFlags.Land | TileFlags.Road, store.TileAt(-8, 8));

        // 1. Before compaction: base ⊕ deltas.
        Assert.True(store.DeltaCount(chunk) > 0);
        var beforeBake = store.Materialise(chunk);

        // 2. After compaction: the baked record.
        var dropped = store.Compact(chunk);
        Assert.True(dropped > 0);
        Assert.Equal(0, store.DeltaCount(chunk));
        var afterBake = store.Materialise(chunk);

        Assert.Equal(beforeBake, afterBake);
        var bounds = store.BoundsOf(chunk);
        var index = (8 - bounds.MinY) * bounds.Width + (-8 - bounds.MinX);
        Assert.Equal(TileFlags.Land | TileFlags.Road, afterBake[index]);

        // 3. Compacting again is idempotent and changes no byte.
        var bytes = store.BakedRecord(chunk)!.Bytes.ToArray();
        Assert.Equal(0, store.Compact(chunk));
        Assert.Equal(bytes, store.BakedRecord(chunk)!.Bytes.ToArray());
        Assert.Equal(afterBake, store.Materialise(chunk));

        // 4. And an edit AFTER a bake still applies on top of the baked record.
        Assert.True(service.Apply(TerrainEditCommand.PaintGround(new MapBounds(-8, 8, -8, 8), TileFlags.Land)).Accepted);
        Assert.Equal(TileFlags.Land, store.TileAt(-8, 8));
        Assert.Equal(TileFlags.Land | TileFlags.Road, store.TileAt(-7, 8));
    }

    /// <summary>
    /// <b>Fuzz: interleaved commands and compactions.</b> A random sequence of valid commands, refused
    /// commands and compactions (per chunk and world-wide) must leave every chunk bit-identical to an
    /// independent oracle — the base with the last accepted paint per tile applied. This is the test that
    /// catches delta ordering and compaction bugs.
    /// </summary>
    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Fuzz_commands_and_compactions_are_bit_identical(int seed)
    {
        var random = new Random(seed);
        var store = NewStore();
        var service = NewService(store, new FakeOccupancy(new TileCoord(0, 0)));

        TileFlags[] allowed = [TileFlags.Land, TileFlags.Road, TileFlags.Land | TileFlags.Road];

        // Oracle: base tiles per chunk, overwritten by every accepted paint.
        var oracle = new Dictionary<ChunkKey, TileFlags[]>();
        TileFlags[] OracleChunk(ChunkKey key)
        {
            if (!oracle.TryGetValue(key, out var tiles))
            {
                tiles = store.Materialise(key);
                oracle[key] = tiles;
            }

            return tiles;
        }

        var accepted = 0;
        for (var step = 0; step < 120; step++)
        {
            var roll = random.Next(100);
            if (roll < 15)
            {
                // Compaction: one chunk or all of them.
                if (random.Next(2) == 0)
                    store.CompactAll();
                else
                    store.Compact(new ChunkKey(random.Next(store.ChunksPerSideX), random.Next(store.ChunksPerSideY)));
                continue;
            }

            var value = allowed[random.Next(allowed.Length)];
            var x0 = Bounds.MinX + random.Next(Bounds.Width - 16);
            var y0 = Bounds.MinY + random.Next(Bounds.Height - 16);
            var w = 1 + random.Next(9);
            var h = 1 + random.Next(9);
            var rect = roll < 25
                ? new MapBounds(Bounds.MaxX - 2, y0, Bounds.MaxX + 4, y0 + h) // out of world: must be refused
                : new MapBounds(x0, y0, x0 + w - 1, y0 + h - 1);

            var result = service.Apply(TerrainEditCommand.PaintGround(rect, value));

            if (!result.Accepted)
            {
                Assert.NotNull(result.Refusal);
                continue;
            }

            accepted++;

            // Mirror the paint into the oracle.
            var minChunk = store.ChunkOf(new TileCoord(rect.MinX, rect.MinY));
            var maxChunk = store.ChunkOf(new TileCoord(rect.MaxX, rect.MaxY));
            for (var cy = minChunk.Cy; cy <= maxChunk.Cy; cy++)
            {
                for (var cx = minChunk.Cx; cx <= maxChunk.Cx; cx++)
                {
                    var key = new ChunkKey(cx, cy);
                    var chunkBounds = store.BoundsOf(key);
                    var tiles = OracleChunk(key);
                    for (var y = Math.Max(rect.MinY, chunkBounds.MinY); y <= Math.Min(rect.MaxY, chunkBounds.MaxY); y++)
                    {
                        for (var x = Math.Max(rect.MinX, chunkBounds.MinX); x <= Math.Min(rect.MaxX, chunkBounds.MaxX); x++)
                            tiles[(y - chunkBounds.MinY) * chunkBounds.Width + (x - chunkBounds.MinX)] = value;
                    }
                }
            }
        }

        Assert.True(accepted > 20, $"the fuzz run must actually paint (seed {seed}: {accepted})");

        foreach (var (key, expected) in oracle)
            Assert.Equal(expected, store.Materialise(key));
    }

    // ------------------------------------------------------------------ out-of-bounds silence

    /// <summary>
    /// Out-of-bounds <b>silence</b> still holds on every edge and corner: a read outside the world returns
    /// <see cref="TileFlags.None"/> and never throws, and a command that reaches outside is refused with
    /// the interior tiles untouched — the write path never clips into the world.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Out_of_bounds_silence_holds_on_every_edge_and_corner()
    {
        var store = NewStore();
        var service = NewService(store);

        // Reads: every edge and corner neighbour.
        for (var x = Bounds.MinX - 2; x <= Bounds.MaxX + 2; x++)
        {
            Assert.Equal(TileFlags.None, store.TileAt(x, Bounds.MinY - 1));
            Assert.Equal(TileFlags.None, store.TileAt(x, Bounds.MaxY + 1));
        }

        for (var y = Bounds.MinY - 2; y <= Bounds.MaxY + 2; y++)
        {
            Assert.Equal(TileFlags.None, store.TileAt(Bounds.MinX - 1, y));
            Assert.Equal(TileFlags.None, store.TileAt(Bounds.MaxX + 1, y));
        }

        foreach (var (x, y) in new[]
                 {
                     (Bounds.MinX - 1, Bounds.MinY - 1), (Bounds.MaxX + 1, Bounds.MinY - 1),
                     (Bounds.MinX - 1, Bounds.MaxY + 1), (Bounds.MaxX + 1, Bounds.MaxY + 1)
                 })
        {
            Assert.Equal(TileFlags.None, store.TileAt(x, y));
        }

        // Writes: every rect that pokes one tile past an edge or corner is refused, and nothing inside
        // moved. Snapshot the whole world before the attempts and compare after.
        var before = new Dictionary<ChunkKey, TileFlags[]>();
        for (var cy = 0; cy < store.ChunksPerSideY; cy++)
        {
            for (var cx = 0; cx < store.ChunksPerSideX; cx++)
                before[new ChunkKey(cx, cy)] = store.Materialise(new ChunkKey(cx, cy));
        }

        var pokes = new[]
        {
            new MapBounds(Bounds.MinX - 1, 0, 3, 3),
            new MapBounds(Bounds.MaxX - 3, 0, Bounds.MaxX + 1, 3),
            new MapBounds(0, Bounds.MinY - 1, 3, 3),
            new MapBounds(0, Bounds.MaxY - 3, 3, Bounds.MaxY + 1),
            new MapBounds(Bounds.MinX - 1, Bounds.MinY - 1, 2, 2),
            new MapBounds(Bounds.MaxX - 2, Bounds.MinY - 1, Bounds.MaxX + 1, 2),
            new MapBounds(Bounds.MinX - 1, Bounds.MaxY - 2, 2, Bounds.MaxY + 1),
            new MapBounds(Bounds.MaxX - 2, Bounds.MaxY - 2, Bounds.MaxX + 1, Bounds.MaxY + 1)
        };

        foreach (var poke in pokes)
        {
            var result = service.Apply(TerrainEditCommand.PaintGround(poke, TileFlags.Road));
            Assert.False(result.Accepted);
            Assert.Equal(TerrainEditRefusalCode.OutOfBounds, result.Refusal!.Code);
            Assert.NotNull(result.Refusal.Tile);
            Assert.True(result.Refusal.Count is > 0);
        }

        Assert.Equal(0, store.Journal.Count);
        Assert.Equal(0, store.EditRevision);
        foreach (var (key, tiles) in before)
            Assert.Equal(tiles, store.Materialise(key));
    }

    /// <summary>
    /// A write path that touches one tile of an otherwise valid rect across a chunk boundary lands in
    /// both chunks, and the command layer invalidates exactly those (the callback a TileGrid hangs off).
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_rect_across_a_chunk_boundary_reports_every_touched_chunk()
    {
        var invalidated = new List<MapBounds>();
        var store = NewStore();
        var service = new TerrainEditService(store, null, invalidated.Add);

        // Boundaries sit at MinX + k*64 = -80, -16, 48: -17..-16 straddles the -16 boundary on both axes.
        var rect = new MapBounds(-17, -17, -16, -16);
        var value = new[] { TileFlags.Road, TileFlags.Land | TileFlags.Road, TileFlags.Land }
            .First(candidate => ExpectedChanged(rect, candidate) == 4);

        var result = service.Apply(TerrainEditCommand.PaintGround(rect, value));

        Assert.True(result.Accepted);
        Assert.Equal(4, result.TilesChanged);
        Assert.Equal(4, result.ChunksTouched);
        Assert.Equal(4, result.Chunks.Count);
        Assert.Equal(4, result.Chunks.Distinct().Count());
        Assert.Equal(result.Chunks.Count, invalidated.Count);

        // Every invalidated rectangle names a chunk that actually holds a changed tile.
        foreach (var chunkBounds in invalidated)
            Assert.Contains(result.Chunks, chunk => store.BoundsOf(chunk) == chunkBounds);
    }
}
