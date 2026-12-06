using System.Text.Json;
using Genelife.Api.Persistence;
using Genelife.Api.Services;
using Genelife.Map;
using Genelife.Map.Store;
using Genelife.Map.Store.Commands;

namespace Genelife.UnitTests.Persistence;

/// <summary>
/// P4's acceptance gates for the world save (<c>docs/plans/worldgen-rewrite/README.md</c> §4): the
/// mutable world survives a reload, an old spec-only save still restores, the spec is explicit and
/// verifies itself by name, a different generator is refused, and persistence does not sit on the tick.
/// </summary>
public class WorldPersistenceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static SimulationEngine NewEngine(int seed = 12) => new()
    {
        MapOptions = new MapOptions { Seed = seed, Width = 128, Height = 128 }
    };

    private static PersistedWorldState JsonRoundTrip(PersistedWorldState state)
    {
        var json = JsonSerializer.Serialize(state, JsonOptions);
        return JsonSerializer.Deserialize<PersistedWorldState>(json, JsonOptions)!;
    }

    private static TerrainEditResult ApplyPaint(SimulationEngine engine, MapBounds rect, TileFlags value)
    {
        var result = engine.ApplyTerrainEdit(TerrainEditCommand.PaintGround(rect, value));
        Assert.NotNull(result);
        Assert.True(result!.Accepted, result.Refusal?.Message);
        return result;
    }

    /// <summary>
    /// The restart proof, engine level: create a world, paint ground through P3's command layer, save the
    /// captured state through JSON (the real serializer), restore into a fresh engine — the same tiles,
    /// the same per-chunk revision and the same global edit counter come back.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Restart_survives_with_the_same_tiles_and_revisions()
    {
        using var original = NewEngine(seed: 31);
        original.Initialize();
        Assert.NotNull(original.MapContext);

        var rect = new MapBounds(-20, -20, -16, -16);
        var applied = ApplyPaint(original, rect, TileFlags.Land | TileFlags.Road);

        var storeBefore = original.MapContext!.Generated.ChunkStore!;
        var chunk = storeBefore.ChunkOf(new TileCoord(-20, -20));
        var revisionBefore = storeBefore.RevisionOf(chunk);
        var tilesBefore = storeBefore.Materialise(chunk);
        var editRevisionBefore = storeBefore.EditRevision;

        var state = JsonRoundTrip(original.CaptureState(original.NetworkIds));
        Assert.Equal(PersistedWorldState.CurrentSchemaVersion, state.SchemaVersion);
        Assert.Equal(editRevisionBefore, state.Map.EditRevision);

        using var restored = new SimulationEngine();
        restored.Restore(state, restored.NetworkIds);

        var storeAfter = restored.MapContext!.Generated.ChunkStore!;
        Assert.Equal(editRevisionBefore, storeAfter.EditRevision);
        Assert.Equal(revisionBefore, storeAfter.RevisionOf(chunk));
        Assert.Equal(tilesBefore, storeAfter.Materialise(chunk));

        // The edit is visible through the map's own read path too, not only the store.
        foreach (var x in Enumerable.Range(rect.MinX, rect.Width))
        {
            foreach (var y in Enumerable.Range(rect.MinY, rect.Height))
                Assert.Equal(TileFlags.Land | TileFlags.Road, restored.MapContext.Generated.FlagsAt(new TileCoord(x, y)));
        }
    }

    /// <summary>
    /// A baked chunk round-trips too: compact the edited chunk, save, restore, and the record bytes are
    /// exactly the pre-save bytes (the canonical encoding, not a re-encode that happens to agree).
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Baked_records_round_trip_byte_for_byte()
    {
        using var original = NewEngine(seed: 9);
        original.Initialize();

        ApplyPaint(original, new MapBounds(-32, -32, 31, 31), TileFlags.Land);
        var storeBefore = original.MapContext!.Generated.ChunkStore!;
        var chunk = storeBefore.ChunkOf(new TileCoord(-32, -32));
        storeBefore.Compact(chunk);
        var bytesBefore = storeBefore.BakedRecord(chunk)!.Bytes.ToArray();

        var state = JsonRoundTrip(original.CaptureState(original.NetworkIds));
        Assert.Contains(state.Map.BakedChunks, baked => baked.Cx == chunk.Cx && baked.Cy == chunk.Cy);

        using var restored = new SimulationEngine();
        restored.Restore(state, restored.NetworkIds);

        var storeAfter = restored.MapContext!.Generated.ChunkStore!;
        Assert.Equal(bytesBefore, storeAfter.BakedRecord(chunk)!.Bytes.ToArray());
        Assert.Equal(storeBefore.Materialise(chunk), storeAfter.Materialise(chunk));
    }

    /// <summary>
    /// Schema 18 compatibility: an old spec-only save (no chunks, no spec object) upgrades to 19 and
    /// restores with no edits and no error — exactly today's regenerate-from-spec behaviour. The payload
    /// is round-tripped through the real SQLite snapshot store, whose LoadLatest runs the migration.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Schema_18_spec_only_save_restores_with_no_edits()
    {
        using var original = NewEngine(seed: 5);
        original.Initialize();
        var current = original.CaptureState(original.NetworkIds);

        var legacy = JsonRoundTrip(current);
        legacy.SchemaVersion = 18;
        legacy.Map.Spec = null;
        legacy.Map.GeneratorVersion = 0;
        legacy.Map.PassManifest = string.Empty;
        legacy.Map.SpecFieldDigests = [];
        legacy.Map.EditRevision = 0;
        legacy.Map.ChunkRevisions = [];
        legacy.Map.BakedChunks = [];
        legacy.Map.Journal = [];
        legacy.Tick = 3;

        var path = Path.Combine(Path.GetTempPath(), $"genelife-p4-v18-{Guid.NewGuid():N}.db");
        try
        {
            using (var snapshots = new SnapshotStore(
                Microsoft.Extensions.Options.Options.Create(new SnapshotStoreOptions { DatabasePath = path })))
            {
                snapshots.InitializeAsync().GetAwaiter().GetResult();
                snapshots.Save(legacy);

                var migrated = snapshots.LoadLatest();
                Assert.NotNull(migrated);
                Assert.Equal(PersistedWorldState.CurrentSchemaVersion, migrated!.SchemaVersion);
                Assert.Equal(18, migrated.MigratedFromVersion);
                Assert.NotNull(migrated.Map.Spec);
                Assert.Equal(0, migrated.Map.EditRevision);
                Assert.Empty(migrated.Map.BakedChunks);
                Assert.Empty(migrated.Map.Journal);

                using var restored = new SimulationEngine();
                restored.Restore(migrated, restored.NetworkIds);

                var store = restored.MapContext!.Generated.ChunkStore!;
                Assert.Equal(0, store.EditRevision);
                Assert.Equal(0, store.BakedChunkCount);
                Assert.Equal(0, store.Journal.Count);

                // And the regenerated world is the same world the v18 save described.
                Assert.Equal(
                    MapGenerator.ComputeSignature(
                        new MapOptions { MapId = legacy.Map.MapId, Version = legacy.Map.Version, Seed = legacy.Map.Seed, Width = legacy.Map.Width, Height = legacy.Map.Height, TileSize = legacy.Map.TileSize },
                        MapGenerationOptions.Default),
                    legacy.Map.CanonicalSignature);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    /// <summary>
    /// The spec round-trips: what is written regenerates the identical canonical signature, and a single
    /// mutated field is refused <b>by name</b> — not with a bare "hash mismatch".
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Spec_round_trips_and_a_mutated_field_is_named()
    {
        using var engine = NewEngine(seed: 17);
        engine.Initialize();
        var map = engine.CaptureState(engine.NetworkIds).Map;

        var plan = PersistedMapCodec.Read(map);
        Assert.Equal(
            MapGenerator.ComputeSignature(plan.Options, plan.Generation),
            map.CanonicalSignature);
        Assert.Equal(plan.Generation, PersistedMapSpec.From(plan.Generation).ToOptions());

        map.Spec!.WaterFraction += 0.01f;
        var error = Assert.Throws<InvalidOperationException>(() => PersistedMapCodec.Read(map));
        Assert.Contains("waterFraction", error.Message, StringComparison.OrdinalIgnoreCase);

        // A partial payload cannot silently fall back to Default: a missing field is caught by digest.
        map.Spec = PersistedMapSpec.From(MapGenerationOptions.Default);
        map.SpecFieldDigests.Remove("roadSpacing");
        var missing = Assert.Throws<InvalidOperationException>(() => PersistedMapCodec.Read(map));
        Assert.Contains("roadSpacing", missing.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// One world, one generator (PO ruling): a save whose generator version or pass manifest differs from
    /// the running build is refused with both named and told it must be regenerated. No seam, no
    /// per-chunk versioning.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_different_generator_version_is_refused_naming_both_versions()
    {
        using var engine = NewEngine(seed: 4);
        engine.Initialize();
        var map = engine.CaptureState(engine.NetworkIds).Map;

        map.GeneratorVersion = MapGenerator.GeneratorVersion + 7;
        var versionError = Assert.Throws<InvalidOperationException>(() => PersistedMapCodec.Read(map));
        Assert.Contains((MapGenerator.GeneratorVersion + 7).ToString(), versionError.Message);
        Assert.Contains(MapGenerator.GeneratorVersion.ToString(), versionError.Message);
        Assert.Contains("regenerated", versionError.Message, StringComparison.OrdinalIgnoreCase);

        map.GeneratorVersion = MapGenerator.GeneratorVersion;
        map.PassManifest = "P1:SomethingElse:1:0:1";
        var manifestError = Assert.Throws<InvalidOperationException>(() => PersistedMapCodec.Read(map));
        Assert.Contains("P1:SomethingElse:1:0:1", manifestError.Message);
        Assert.Contains(MapGenerator.ComputePassManifest(), manifestError.Message);
        Assert.Contains("regenerated", manifestError.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The persistence path is not on the tick: the mean tick cost of a world carrying a restored edit
    /// store is measured against the same world generated fresh. The numbers are printed for the PR; the
    /// assertion is deliberately loose because tick cost is noisy, but a capture-per-tick regression would
    /// be orders of magnitude, not percent.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Persistence_does_not_regress_the_tick()
    {
        using var plain = NewEngine(seed: 21);
        plain.Initialize();
        Warmplain(plain);
        var baseline = MeasureTick(plain);

        using var restoredEngine = NewEngine(seed: 21);
        restoredEngine.Initialize();
        ApplyPaint(restoredEngine, new MapBounds(-40, -40, 23, 23), TileFlags.Land);
        var state = JsonRoundTrip(restoredEngine.CaptureState(restoredEngine.NetworkIds));
        using var reloaded = new SimulationEngine();
        reloaded.Restore(state, reloaded.NetworkIds);
        Warmplain(reloaded);
        var withStore = MeasureTick(reloaded);

        Console.WriteLine(
            $"P4 tick cost: fresh world mean {baseline:F3} ms/tick; world with a restored edit store " +
            $"{withStore:F3} ms/tick over 300 ticks each.");

        Assert.True(withStore < baseline * 3 + 1,
            $"the restored world ticks at {withStore:F3} ms vs {baseline:F3} ms — persistence has reached the hot path");
    }

    private static void Warmplain(SimulationEngine engine)
    {
        for (var i = 0; i < 50; i++)
            engine.Tick(1f / 20f);
    }

    private static double MeasureTick(SimulationEngine engine)
    {
        const int ticks = 300;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < ticks; i++)
            engine.Tick(1f / 20f);
        watch.Stop();
        return watch.Elapsed.TotalMilliseconds / ticks;
    }
}
