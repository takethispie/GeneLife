using System.Text.RegularExpressions;
using Marten;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Genelife.Api.Persistence;

/// <summary>
/// The world's tile plane, kept in the database Marten already uses (P1,
/// <c>docs/plans/event-sourced-world-state.md</c> §3.2 and §5).
///
/// <para>
/// One row per <b>world identity</b> in a <c>map_planes</c> table beside <c>snapshots</c> and the document
/// tables, in the same schema as them (<see cref="Marten.StoreOptions.DatabaseSchemaName"/>):
/// </para>
/// <list type="bullet">
/// <item><description><c>spec_hash</c>, <c>generator_version</c>, <c>pass_manifest</c> — the world
/// identity, and the primary key: one row per world identity, never one per capture. The spec hash alone
/// is not unique because it is hashed from the generation options only, so a generator-version bump keeps
/// it while producing a different world;</description></item>
/// <item><description><c>encoding_version</c> — the plane payload's own encoding version, independent of
/// the snapshot schema so it can move on its own;</description></item>
/// <item><description><c>width</c>, <c>height</c>, <c>chunk_size</c> — the extent the payload must decode
/// to, restated rather than inferred;</description></item>
/// <item><description><c>digest</c> — SHA-256 (hex) over <c>payload</c>, so a truncated or spliced plane is
/// refused instead of served as terrain;</description></item>
/// <item><description><c>payload</c> — the encoded plane (<c>bytea</c>): per chunk, the chunk wire
/// protocol's run list in chunk-local coordinates, in chunk order, under the plane's own header
/// (<see cref="MapPlaneCodec"/>);</description></item>
/// <item><description><c>created_at</c> — when this row's payload was written; a terrain change rewrites
/// the row, so it is the plane's "as of" stamp, not its first write.</description></item>
/// </list>
///
/// <para>
/// <b>Write paths.</b> The plane is written when it is created or changed — never on a capture: after a
/// world is created (<c>SimulationManager.CreateMap</c> / <c>StartSimulation</c>), after an accepted
/// <c>POST /api/map/edits</c> commit (<c>SimulationManager.ApplyTerrainEdit</c>), and after a chunk-store
/// bake, which happens <i>inside</i> that same commit (<c>ChunkStore.Write</c> auto-compacts at
/// <c>CompactionThreshold</c>) and so is covered by the same write. <b>Read path.</b> Boot only:
/// <see cref="MapPlaneCodec.Resolve"/> resolves the row the snapshot points at and decodes it, so the
/// loader never generates a plane it already has.
/// </para>
///
/// <para>
/// <b>When the plane is rewritten, and what proves it afterwards</b> (P4's (a), stated here because this is where
/// the rewrite happens). The row is <b>rewritten in place, never appended</b>, on exactly those write paths: world
/// creation, an accepted terrain-edit commit whose <c>TilesChanged</c> is non-zero, and the belt in
/// <c>SimulationManager.SaveSnapshot</c> for a world that reaches a capture with no pointer. A chunk-store bake is
/// not a fourth path — <c>ChunkStore.Write</c> bakes inside the edit commit, so the same write covers it. A rewrite
/// re-encodes the <b>whole</b> plane (<see cref="MapPlaneCodec.Encode"/> walks every chunk of the world) and
/// recomputes the payload's SHA-256, so <b>an edit-heavy run pays one full encode, one full payload write and one
/// full digest per accepted edit commit</b> — O(plane) per commit, not O(tiles changed). That is the cost of the
/// plane being one blob rather than a delta log; it is bounded by the edit rate, not by the tick rate, because a
/// capture never rewrites the plane.
/// </para>
///
/// <para>
/// <b>What proves a rewritten plane.</b> Three checks, all of them in <see cref="MapPlaneCodec.Resolve"/> and all
/// of them refusals rather than repairs: <b>identity</b> — the row whose spec hash, generator version and pass
/// manifest equal the pointer's (<see cref="MapPlaneRefusedException.WrongIdentity"/>); the <b>digest</b> —
/// SHA-256 over the payload, recomputed at boot and compared with the pointer's
/// (<see cref="MapPlaneRefusedException.BadDigest"/>); and the <b>dimensions</b> — the payload's own header
/// restates the extent the save names (<see cref="MapPlaneRefusedException.WrongDimensions"/>). Together they prove
/// the stored payload is intact and is <i>this</i> world's plane.
/// </para>
///
/// <para>
/// <b>What they do not prove, stated rather than implied.</b> Nothing compares the decoded plane with a replay of
/// the chunk store's journal, so <b>plane/journal consistency after a rewrite is not checked</b> — and the plan's
/// "sampled chunk digests after an edit-heavy run" is evidence nobody has produced. It holds by construction
/// instead: the plane is encoded from the same dense array the journal's writes patch in place, and a journal
/// delta carries a tile's <i>absolute</i> value, so replaying the journal onto a plane that already contains the
/// edit is idempotent — and a plane that is one edit behind is brought forward by the same replay. A plane encoded
/// from the wrong array would still match its own digest, and that is the gap: it is recorded in the plan (§5, P4)
/// rather than covered by a check that does not exist.
/// </para>
///
/// <para>
/// <b>Retention</b> (<see cref="MapPlaneRetentionOptions"/>): each <see cref="Save"/> keeps the newest
/// <c>Persistence:MapPlanes:Keep</c> rows — two by default — and deletes the rest in the same transaction as its
/// write, so the table is bounded by the planes a boot can resolve rather than by how many worlds have been
/// generated. Every world identity used to leave a full plane behind that nothing read again; at ~10–20 MB a plane
/// that is the largest per-row cost in the database. The plane the newest save points at is never a candidate, and
/// neither is the row just written; the write that prunes logs the rows it removed and what it kept.
/// </para>
/// </summary>
public sealed partial class PostgresMapPlaneStore : IMapPlaneStore, IDisposable
{
    /// <summary>The table the stored planes live in, beside the snapshot journal.</summary>
    public const string TableName = "map_planes";

    /// <summary>The index the boot-time resolution reads by (the snapshot carries only the spec hash).</summary>
    public const string SpecHashIndexName = "idx_map_planes_spec_hash";

    private readonly IDocumentStore documentStore;

    /// <summary>
    /// Owns its data source rather than borrowing the container's, exactly like
    /// <see cref="PostgresSnapshotStore"/>: it is a singleton disposed with the host, and owning the pool
    /// keeps its connections out of every other component's disposal path. Creating it does not connect.
    /// </summary>
    private readonly NpgsqlDataSource dataSource;

    /// <summary>
    /// The newest <c>Keep</c> planes survive a write, counted from the newest <c>created_at</c> down. Clamped at
    /// zero, where zero means "keep every plane": a negative setting is read as the escape hatch rather than as
    /// "delete everything", because the safe direction for a pruner is fewer rows.
    /// </summary>
    private readonly int keepPlanes;

    private readonly ILogger<PostgresMapPlaneStore>? logger;

    private bool initialized;

    public PostgresMapPlaneStore(
        IDocumentStore documentStore,
        string connectionString,
        MapPlaneRetentionOptions? retention = null,
        ILogger<PostgresMapPlaneStore>? logger = null)
    {
        this.documentStore = documentStore;
        keepPlanes = Math.Max(0, retention?.Keep ?? MapPlaneRetentionOptions.DefaultKeep);
        this.logger = logger;
        dataSource = NpgsqlDataSource.Create(connectionString);
    }

    /// <summary>
    /// Creates the plane table and its index if they are absent, and applies the table's autovacuum policy
    /// (<see cref="PostgresAutovacuum.Planes"/>) on <b>every</b> start — so a store created against a database that
    /// already has the table still gets the policy. The table is beside the Marten documents and shares their
    /// schema, so per-schema test isolation covers it for free; it is not a Marten-managed object because nothing
    /// queries inside it.
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (initialized)
            return;

        var table = QualifiedTable();
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"""
                CREATE TABLE IF NOT EXISTS {table} (
                    spec_hash text NOT NULL,
                    generator_version integer NOT NULL,
                    pass_manifest text NOT NULL,
                    encoding_version integer NOT NULL,
                    width integer NOT NULL,
                    height integer NOT NULL,
                    chunk_size integer NOT NULL,
                    digest text NOT NULL,
                    payload bytea NOT NULL,
                    created_at timestamptz NOT NULL DEFAULT now(),
                    CONSTRAINT pk_map_planes PRIMARY KEY (spec_hash, generator_version, pass_manifest)
                );
                CREATE INDEX IF NOT EXISTS {SpecHashIndexName} ON {table} (spec_hash);
                """;
            await command.ExecuteNonQueryAsync(ct);
        }

        // A plane row is ~10-20 MB and is rewritten in place on every accepted terrain edit, so a dead row is not a
        // rounding error: the default trigger (~51 dead tuples) would hold hundreds of megabytes of dead planes.
        await PostgresAutovacuum.ApplyToTableAsync(connection, table, PostgresAutovacuum.Planes, logger, ct);

        initialized = true;
    }

    /// <summary>
    /// Drops the plane table, so <see cref="InitializeAsync"/> re-provisions it. Only the world-store reset
    /// (<see cref="IWorldStoreReset"/>) calls this: the table and its DDL live here, so the reset names no
    /// table of its own. The plane is the replaced world's terrain, so it leaves with the rest of the store.
    /// </summary>
    public async Task DropAsync(CancellationToken ct = default)
    {
        // Unconditional: the table may already be gone (a reset that failed after this step), and a reset
        // must be re-runnable.
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP TABLE IF EXISTS {QualifiedTable()}";
        await command.ExecuteNonQueryAsync(ct);

        // The next InitializeAsync must run its DDL: the table it guarded is gone.
        initialized = false;
    }

    public IReadOnlyList<MapPlaneRecord> Load(string specHash)
    {
        EnsureInitialized();

        using var connection = dataSource.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT spec_hash, generator_version, pass_manifest, encoding_version,
                   width, height, chunk_size, digest, payload, created_at
            FROM {QualifiedTable()}
            WHERE spec_hash = @spec_hash
            ORDER BY created_at DESC
            """;
        command.Parameters.AddWithValue("spec_hash", specHash);

        var rows = new List<MapPlaneRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new MapPlaneRecord(
                reader.GetString(0),
                reader.GetInt32(1),
                reader.GetString(2),
                reader.GetInt32(3),
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetString(7),
                (byte[])reader[8],
                reader.GetFieldValue<DateTimeOffset>(9)));
        }

        return rows;
    }

    /// <summary>
    /// Writes the plane for its identity and prunes the table to its bound — both in <b>one transaction</b>, so a
    /// write cannot commit its row while the prune is lost.
    ///
    /// <para>
    /// <paramref name="referencedByLatestSave"/> is the identity the newest save still points at — the plane a boot
    /// would resolve right now, before this write moves the pointer. It is <b>never deleted</b>: the pointer moves
    /// only after this returns (<c>SimulationEngine.AttachMapPlane</c>) and the next capture is what records the new
    /// one, so between the two the old identity is the only plane the save can resolve. Pass null when no save
    /// points at a plane yet (a fresh world, whose journal was cleared before this write).
    /// </para>
    /// </summary>
    public void Save(MapPlaneRecord plane, MapPlaneIdentity? referencedByLatestSave)
    {
        ArgumentNullException.ThrowIfNull(plane);
        EnsureInitialized();

        using var connection = dataSource.OpenConnection();
        using var transaction = connection.BeginTransaction();

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = $"""
                INSERT INTO {QualifiedTable()} (
                    spec_hash, generator_version, pass_manifest, encoding_version,
                    width, height, chunk_size, digest, payload, created_at)
                VALUES (@spec_hash, @generator_version, @pass_manifest, @encoding_version,
                        @width, @height, @chunk_size, @digest, @payload, @created_at)
                ON CONFLICT (spec_hash, generator_version, pass_manifest) DO UPDATE SET
                    encoding_version = EXCLUDED.encoding_version,
                    width = EXCLUDED.width,
                    height = EXCLUDED.height,
                    chunk_size = EXCLUDED.chunk_size,
                    digest = EXCLUDED.digest,
                    payload = EXCLUDED.payload,
                    created_at = EXCLUDED.created_at
                """;
            command.Parameters.AddWithValue("spec_hash", plane.SpecHash);
            command.Parameters.AddWithValue("generator_version", plane.GeneratorVersion);
            command.Parameters.AddWithValue("pass_manifest", plane.PassManifest);
            command.Parameters.AddWithValue("encoding_version", plane.EncodingVersion);
            command.Parameters.AddWithValue("width", plane.Width);
            command.Parameters.AddWithValue("height", plane.Height);
            command.Parameters.AddWithValue("chunk_size", plane.ChunkSize);
            command.Parameters.AddWithValue("digest", plane.Digest);
            command.Parameters.AddWithValue("payload", plane.Payload);
            command.Parameters.AddWithValue("created_at", plane.CreatedAt);
            command.ExecuteNonQuery();
        }

        Prune(connection, transaction, plane.Identity, referencedByLatestSave ?? plane.Identity);

        transaction.Commit();
    }

    /// <summary>
    /// Keeps the newest <see cref="keepPlanes"/> rows by <c>created_at DESC</c> and deletes the rest, in the
    /// transaction that just wrote <paramref name="written"/>.
    ///
    /// <para>
    /// <b>The delete is a bound, not a sweep, and it deletes fewer rather than more when the table is ambiguous.</b>
    /// The rows to keep are chosen first (<c>LIMIT @keep</c>), and the cut is the oldest <i>kept</i>
    /// <c>created_at</c>, never a row position: rows sharing that stamp on the boundary are kept whole, so a
    /// concurrent write that lands in the same instant cannot make the pruner delete one of them. Two identities are
    /// excluded unconditionally — the row just written and the row the newest save points at — so neither the plane
    /// the next capture will name nor the plane a boot would resolve right now can be removed here, even if a
    /// caller handed over a stale <c>created_at</c> that put the new row below the bound. A write that finds nothing
    /// beyond the bound deletes nothing and says nothing.
    /// </para>
    /// </summary>
    private void Prune(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        MapPlaneIdentity written,
        MapPlaneIdentity referencedByLatestSave)
    {
        // 0 is the documented escape hatch: keep every plane, prune nothing.
        if (keepPlanes <= 0)
            return;

        var table = QualifiedTable();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            WITH kept AS (
                SELECT created_at
                FROM {table}
                ORDER BY created_at DESC
                LIMIT @keep
            ),
            pruned AS (
                DELETE FROM {table} doomed
                WHERE doomed.created_at < (SELECT min(created_at) FROM kept)
                  AND NOT (doomed.spec_hash = @written_spec_hash
                           AND doomed.generator_version = @written_generator_version
                           AND doomed.pass_manifest = @written_pass_manifest)
                  AND NOT (doomed.spec_hash = @pointer_spec_hash
                           AND doomed.generator_version = @pointer_generator_version
                           AND doomed.pass_manifest = @pointer_pass_manifest)
                RETURNING 1
            )
            SELECT (SELECT count(*) FROM pruned),
                   (SELECT min(created_at) FROM kept)
            """;
        command.Parameters.AddWithValue("keep", keepPlanes);
        command.Parameters.AddWithValue("written_spec_hash", written.SpecHash);
        command.Parameters.AddWithValue("written_generator_version", written.GeneratorVersion);
        command.Parameters.AddWithValue("written_pass_manifest", written.PassManifest);
        command.Parameters.AddWithValue("pointer_spec_hash", referencedByLatestSave.SpecHash);
        command.Parameters.AddWithValue("pointer_generator_version", referencedByLatestSave.GeneratorVersion);
        command.Parameters.AddWithValue("pointer_pass_manifest", referencedByLatestSave.PassManifest);

        long prunedRows;
        DateTimeOffset? oldestKeptAt;
        using (var reader = command.ExecuteReader())
        {
            // The insert above guarantees at least one kept row, so a result row always exists.
            if (!reader.Read())
                return;

            prunedRows = reader.GetInt64(0);
            oldestKeptAt = reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1);
        }

        if (prunedRows == 0)
            return;

        // One line per write that prunes, so the bound is observable: a line that stops appearing is a pruner that
        // stopped, and is not mistaken for a table that was never growing.
        logger?.LogInformation(
            "Map plane retention (P4) removed {PrunedRows} row(s) from map_planes and kept the newest {Keep}; oldest "
            + "kept written {OldestKeptAt:o}, this write is {Written}, the newest save points at {Pointer}. "
            + "Unpruned, the table grows by one ~10-20 MB plane per world identity, forever.",
            prunedRows,
            keepPlanes,
            oldestKeptAt,
            written.Describe(),
            referencedByLatestSave.Describe());
    }

    private void EnsureInitialized()
    {
        if (!initialized)
            throw new InvalidOperationException("Map plane store is not initialized");
    }

    /// <summary>
    /// The plane table, qualified with Marten's schema so it sits beside the document tables and
    /// <c>snapshots</c>. The schema name is validated before it reaches DDL; anything unsafe falls back to
    /// <c>public</c> rather than being interpolated.
    /// </summary>
    private string QualifiedTable()
    {
        var schema = documentStore.Options.DatabaseSchemaName;
        if (string.IsNullOrWhiteSpace(schema) || !SchemaName().IsMatch(schema))
            schema = "public";

        return $"\"{schema}\".\"{TableName}\"";
    }

    public void Dispose()
    {
        initialized = false;
        dataSource.Dispose();
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex SchemaName();
}
