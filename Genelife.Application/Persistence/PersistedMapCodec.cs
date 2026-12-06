using Genelife.Map;
using Genelife.Map.Store;

namespace Genelife.Api.Persistence;

/// <summary>
/// The one translation between the live world and <see cref="PersistedMap"/>
/// (<c>docs/plans/worldgen-rewrite/README.md</c> §4 P4).
///
/// <para>
/// <b>Write:</b> the explicit spec, the generator identity, the canonical signature and its per-field
/// digests, then the chunk store's captured state (baked record bytes + journal deltas + revisions) —
/// never the tile grid.
/// </para>
///
/// <para>
/// <b>Schema 21 (P1):</b> the capture also writes the world's plane <b>pointer</b>
/// (<see cref="PersistedMap.Plane"/>), and the read below validates the world as before — the plane itself
/// is resolved, digested and decoded by <see cref="MapPlaneCodec.Resolve"/> before a restore builds
/// anything. This type stays the one translation for the spec and the chunk store; the plane has its own
/// codec because it has its own table.
/// </para>
///
/// <para>
/// <b>Read:</b> validate the generator identity (a different version/manifest is refused, not migrated),
/// rebuild the generation options field by field, prove the persisted spec still hashes to the persisted
/// signature (naming any field whose digest moved) and hand back a plan: the map options, the generation
/// options and the store snapshot. Regeneration itself is the caller's job — this type never builds a
/// world, so restoring keeps using exactly the path a world creation uses.
/// </para>
/// </summary>
public static class PersistedMapCodec
{
    /// <summary>
    /// Captures a live world into <paramref name="target"/> and returns it.
    ///
    /// <para>
    /// <paramref name="plane"/> is the world's <b>plane pointer</b> — its identity, encoding version,
    /// extent and payload digest — never the plane's bytes (schema 21, P1). The caller supplies it because
    /// only the writer of the plane knows its digest: the plane is encoded and stored when the ground is
    /// created or changed, not on this capture, so a capture reads the digest it recorded rather than
    /// re-encoding 256 million tiles every 600 ticks.
    /// </para>
    /// </summary>
    public static PersistedMap Capture(
        PersistedMap target,
        MapOptions options,
        MapGenerationOptions generation,
        GeneratedMap generated,
        MapPlaneReference? plane = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(generation);
        ArgumentNullException.ThrowIfNull(generated);

        target.MapId = options.MapId;
        target.Plane = plane;
        target.SpecVersion = options.Version;
        target.Seed = options.Seed;
        target.Width = options.Width;
        target.Height = options.Height;
        target.TileSize = options.TileSize;
        // Deliberately NOT written: the legacy nullable options object. Schema 19 writes the explicit
        // spec below, where every field is named and a partial payload cannot become Default.
        target.GenerationOptions = null;
        target.Spec = PersistedMapSpec.From(generation); // the source of truth from schema 19
        target.GeneratorVersion = MapGenerator.GeneratorVersion;
        target.PassManifest = MapGenerator.ComputePassManifest();
        target.CanonicalSignature = generated.CanonicalSignature;
        target.SpecFieldDigests = new Dictionary<string, string>(
            MapGenerator.SpecFieldDigests(options, generation), StringComparer.Ordinal);

        var store = generated.ChunkStore;
        if (store is null)
        {
            // No mutable store: the world is the spec alone. Schema 19 still writes an empty store,
            // which is exactly what a v18 save meant.
            target.EditRevision = 0;
            target.ChunkRevisions = [];
            target.BakedChunks = [];
            target.Journal = [];
            return target;
        }

        var snapshot = store.Capture();
        target.EditRevision = snapshot.EditRevision;
        target.ChunkRevisions = snapshot.ChunkRevisions
            .Select(entry => new PersistedChunkRevision
            {
                Cx = entry.Chunk.Cx,
                Cy = entry.Chunk.Cy,
                Revision = entry.Revision
            })
            .ToList();
        target.BakedChunks = snapshot.BakedChunks
            .Select(chunk => new PersistedBakedChunk
            {
                Cx = chunk.Chunk.Cx,
                Cy = chunk.Chunk.Cy,
                Bytes = Convert.ToBase64String(chunk.Bytes)
            })
            .ToList();
        target.Journal = snapshot.Journal
            .Select(segment => new PersistedJournalChunk
            {
                Cx = segment.Chunk.Cx,
                Cy = segment.Chunk.Cy,
                Deltas = segment.Deltas
                    .Select(delta => new PersistedTileDelta
                    {
                        TileIndex = delta.TileIndex,
                        Value = (byte)delta.Value,
                        Revision = delta.Revision,
                        IntentKind = delta.Intent.Kind,
                        IntentParameter0 = delta.Intent.Parameter0,
                        IntentParameter1 = delta.Intent.Parameter1
                    })
                    .ToList()
            })
            .ToList();

        return target;
    }

    /// <summary>
    /// Validates a saved world and turns it into a restore plan.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The save was produced by a different generator (version or pass manifest), carries no explicit
    /// spec, or its spec no longer matches its own canonical signature.
    /// </exception>
    /// <exception cref="InvalidDataException">A store payload is malformed (bad base64, bad indices).</exception>
    public static PersistedMapRestorePlan Read(PersistedMap map)
    {
        ArgumentNullException.ThrowIfNull(map);

        if (map.Spec is null)
            throw new InvalidOperationException(
                "The persisted world carries no explicit generation spec (map.spec is null). A schema-19 " +
                "save must write every generation field; the world must be regenerated from a new save.");

        if (map.Width <= 0 || map.Height <= 0)
            throw new InvalidOperationException(
                $"The persisted world has an invalid extent {map.Width}x{map.Height}.");

        EnsureSameGenerator(map);

        var generation = map.Spec.ToOptions();

        // The layout version (Map.Version) moves as buildings are placed; the SPEC version does not.
        // Pre-19 saves did not carry it separately, so a migrated world uses the layout version, which
        // is exactly what the old restore path fed the generator.
        var specVersion = map.SpecVersion != 0 ? map.SpecVersion : map.Version;

        var options = new MapOptions
        {
            MapId = map.MapId,
            Version = specVersion,
            Seed = map.Seed,
            Width = map.Width,
            Height = map.Height,
            TileSize = map.TileSize
        };

        EnsureSpecIsItself(map, options, generation);

        var store = new ChunkStoreSnapshot(
            map.EditRevision,
            (map.ChunkRevisions ?? []).Select(entry => new ChunkRevisionEntry(
                new ChunkKey(entry.Cx, entry.Cy), entry.Revision)).ToList(),
            (map.BakedChunks ?? []).Select(chunk => new BakedChunkRecord(
                new ChunkKey(chunk.Cx, chunk.Cy), DecodeBytes(chunk))).ToList(),
            (map.Journal ?? []).Select(segment => new JournalChunkDeltas(
                new ChunkKey(segment.Cx, segment.Cy),
                (segment.Deltas ?? []).Select(delta => new TileDelta(
                    new ChunkKey(segment.Cx, segment.Cy),
                    delta.TileIndex,
                    (TileFlags)delta.Value,
                    delta.Revision,
                    new TileEditIntent(delta.IntentKind, delta.IntentParameter0, delta.IntentParameter1)))
                .ToArray())).ToList());

        return new PersistedMapRestorePlan(options, generation, map.Version, store);
    }

    private static void EnsureSameGenerator(PersistedMap map)
    {
        var runningVersion = MapGenerator.GeneratorVersion;
        if (map.GeneratorVersion != runningVersion)
            throw new InvalidOperationException(
                $"This world was generated by generator version {map.GeneratorVersion}, but this build runs " +
                $"generator version {runningVersion}. A world carries exactly one generator version; this " +
                "world must be regenerated (POST /api/map/create) — it cannot be restored.");

        var runningManifest = MapGenerator.ComputePassManifest();
        if (!string.Equals(map.PassManifest, runningManifest, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"This world was generated by pass manifest '{map.PassManifest}', but this build runs " +
                $"'{runningManifest}'. A world carries exactly one pass manifest; this world must be " +
                "regenerated (POST /api/map/create) — it cannot be restored.");
    }

    private static void EnsureSpecIsItself(PersistedMap map, MapOptions options, MapGenerationOptions generation)
    {
        var fields = MapGenerator.DescribeSpec(options, generation);
        var changed = new List<string>();

        foreach (var (field, value) in fields)
        {
            var recomputed = MapGenerator.FieldDigest(field, value);
            if (!(map.SpecFieldDigests ?? []).TryGetValue(field, out var saved))
                changed.Add($"{field} (missing from the saved digest map)");
            else if (!string.Equals(saved, recomputed, StringComparison.OrdinalIgnoreCase))
                changed.Add($"{field} (saved {saved}, recomputed {recomputed})");
        }

        var known = fields.Select(field => field.Field).ToHashSet(StringComparer.Ordinal);
        changed.AddRange((map.SpecFieldDigests ?? []).Keys
            .Where(field => !known.Contains(field))
            .Select(field => $"{field} (not a spec field)"));

        var recomputedSignature = MapGenerator.ComputeSignature(options, generation);
        var signatureMatches =
            string.IsNullOrWhiteSpace(map.CanonicalSignature) ||
            string.Equals(map.CanonicalSignature, recomputedSignature, StringComparison.OrdinalIgnoreCase);

        if (changed.Count == 0 && signatureMatches)
            return;

        if (changed.Count == 0)
            throw new InvalidOperationException(
                "The persisted generation spec does not reproduce its canonical signature " +
                $"({map.CanonicalSignature}) — the recomputed signature is {recomputedSignature}. The saved " +
                "per-field digests match, so the payload was altered in a way this save cannot identify; " +
                "the world must be regenerated.");

        throw new InvalidOperationException(
            "The persisted generation spec no longer matches its saved field digests, so the world cannot " +
            $"be restored safely. Changed field(s): {string.Join(", ", changed)}. The world must be " +
            "regenerated.");
    }

    private static byte[] DecodeBytes(PersistedBakedChunk chunk)
    {
        try
        {
            return Convert.FromBase64String(chunk.Bytes ?? string.Empty);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException(
                $"Baked chunk ({chunk.Cx},{chunk.Cy}) is not valid base64.", exception);
        }
    }
}

/// <summary>
/// Everything a restore needs, validated: the map identity, the generation options rebuilt from the
/// explicit spec, and the store state to rehydrate after the base is regenerated.
///
/// <para>
/// P1 keeps this contract: a restore decodes the world's stored plane instead of regenerating it, so
/// "the base" is the decoded array (<see cref="MapPlaneCodec.Resolve"/>) and the store snapshot below is
/// rehydrated onto it exactly as before. The edits are idempotent writes of what the plane already
/// contains, so replaying them onto a plane that was stored after them changes nothing — and replaying
/// them onto a plane stored before them is what makes the world whole.
/// </para>
/// </summary>
public sealed record PersistedMapRestorePlan(
    MapOptions Options,
    MapGenerationOptions Generation,
    int LayoutVersion,
    ChunkStoreSnapshot Store)
{
    /// <summary>True when the save carries at least one edit (a schema-18 save carries none).</summary>
    public bool HasEdits => !Store.IsEmpty;
}
