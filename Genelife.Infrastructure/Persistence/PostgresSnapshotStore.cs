using System.Text.Json;
using System.Text.RegularExpressions;
using Marten;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Genelife.Api.Persistence;

/// <summary>
/// The world snapshot, kept in the database Marten already uses (P0,
/// <c>docs/plans/event-sourced-world-state.md</c> §3.5: one database, and it is Postgres).
///
/// One row per capture in a <c>snapshots</c> table beside the document tables, in the same schema
/// as them (<see cref="Marten.StoreOptions.DatabaseSchemaName"/>): <c>tick</c>, <c>schema_version</c>,
/// the payload, and a descending index on <c>tick</c> so <see cref="LoadLatest"/> — the port's only
/// read — is an index-only scan of one row. There is no file-backed store, no second retention story
/// and no migration ladder: a row whose <c>schema_version</c> is not the current one is REFUSED
/// (<see cref="SnapshotSchemaVersionException"/>), never upgraded and never silently dropped.
///
/// The payload is the mutated-world JSON the previous store wrote, and since P2 it carries <b>no entity
/// collection</b> (<c>docs/plans/event-sourced-world-state.md</c> §5): a capture is the world's spec, seed, option
/// bags, tick, chunk store and journal, metric histories, the plane pointer and the ten collections a load still
/// reads. Entity state lives once, in the documents, and never rides this payload — which is what took a capture
/// from 5.87 MB to kilobytes.
///
/// <para>
/// <b>Retention</b> (<see cref="SnapshotRetentionOptions"/>): each <see cref="Save"/> keeps the newest
/// <c>Persistence:Snapshots:Keep</c> rows — five by default — and deletes the rest in the same transaction as its
/// insert, so the journal is bounded by the payload and not by how long the world runs. The save that prunes logs
/// how many rows it removed and the oldest tick it kept; a pruner that stops is therefore visible as a line that
/// stops appearing, and a table that stopped growing is not mistaken for one that never grew. <c>Keep: 0</c> is the
/// documented escape hatch that keeps every row.
/// </para>
///
/// <para>
/// <b>Postgres maintenance</b> (P4's (b), <see cref="PostgresAutovacuum"/>): this store is where the policy is
/// applied, because it is the store created first and the one whose table is rewritten every checkpoint cycle.
/// <c>snapshots</c> gets a threshold-driven autovacuum policy (five live rows of ~0.15 MB each, so a dead row is
/// 0.15 MB and the default's ~51-dead-tuple trigger would hold ~7 MB of dead captures), re-applied on <b>every</b>
/// start so a database that predates it is brought up to date without a migration. The projection documents are a
/// different case and are <b>not</b> covered here: they are Marten's <c>mt_doc_*</c> tables, which nothing of ours
/// may touch, and the autovacuum GUCs cannot be set at database or role level either (they are SIGHUP context), so
/// they keep the server default unless an operator sets it in the server configuration — stated in the plan (§5,
/// P4 (3)) rather than claimed as applied.
/// </para>
/// </summary>
public sealed partial class PostgresSnapshotStore : ISnapshotStore, IDisposable
{
    /// <summary>The table the snapshot journal lives in, beside the Marten document tables.</summary>
    public const string TableName = "snapshots";

    /// <summary>The descending index <see cref="LoadLatest"/> resolves "highest tick wins" through.</summary>
    public const string TickIndexName = "idx_snapshots_tick";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IDocumentStore documentStore;

    /// <summary>
    /// The store owns its data source rather than borrowing the container's: it is a singleton
    /// disposed with the host, and owning the pool keeps its connections out of every other
    /// component's disposal path. Creating it does not connect, so a database that is down is
    /// reported by <see cref="InitializeAsync"/>, not by construction.
    /// </summary>
    private readonly NpgsqlDataSource dataSource;

    /// <summary>
    /// The newest <c>Keep</c> snapshots survive a save, counted from the highest tick down. Clamped at zero, where
    /// zero means "keep every snapshot": a negative setting is read as the escape hatch rather than as "delete
    /// everything", because the safe direction for a pruner is fewer rows.
    /// </summary>
    private readonly int keepSnapshots;

    private readonly ILogger<PostgresSnapshotStore>? logger;

    private bool initialized;

    public PostgresSnapshotStore(
        IDocumentStore documentStore,
        string connectionString,
        SnapshotRetentionOptions? retention = null,
        ILogger<PostgresSnapshotStore>? logger = null)
    {
        this.documentStore = documentStore;
        keepSnapshots = Math.Max(0, retention?.Keep ?? SnapshotRetentionOptions.DefaultKeep);
        this.logger = logger;
        dataSource = NpgsqlDataSource.Create(connectionString);
    }

    /// <summary>
    /// Creates the snapshot table and its index if they are absent. The table is beside the Marten
    /// documents and shares their schema, so per-schema test isolation covers it for free; it is not
    /// a Marten-managed object because nothing queries it but this store.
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
                    tick bigint NOT NULL,
                    schema_version integer NOT NULL,
                    snapshot_json text NOT NULL,
                    created_at timestamptz NOT NULL DEFAULT now()
                );
                CREATE INDEX IF NOT EXISTS {TickIndexName} ON {table} (tick DESC);
                """;
            await command.ExecuteNonQueryAsync(ct);
        }

        // Postgres maintenance (P4). This runs on every start, not only when the table is created, so an existing
        // database gets the policy on the next boot; it is idempotent and it moves no schema version. It covers the
        // table this store owns and nothing else: the projection documents are Marten's tables, which no statement
        // of ours may touch, and the autovacuum GUCs cannot be set at database level either — see the plan (§5,
        // P4 (3)) for the server-configuration step an operator takes instead.
        await PostgresAutovacuum.ApplyToTableAsync(connection, table, PostgresAutovacuum.Snapshots, logger, ct);

        initialized = true;
    }

    /// <summary>
    /// Drops the snapshot table, so <see cref="InitializeAsync"/> re-provisions it. Only the world-store
    /// reset (<see cref="IWorldStoreReset"/>) calls this: the table and its DDL live here, so the reset
    /// names no table of its own.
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

    /// <summary>
    /// Writes one capture and prunes the journal to its bound — both in <b>one transaction</b>, so a save cannot
    /// commit its row while the prune is lost. A store that kept every row grows ~18 MB/hour and ~430 MB/day at P2's
    /// ~0.15 MB per capture (P4); this is the bound that stops it.
    /// </summary>
    public void Save(PersistedWorldState state)
    {
        EnsureInitialized();

        var json = JsonSerializer.Serialize(state, JsonOptions);

        using var connection = dataSource.OpenConnection();
        using var transaction = connection.BeginTransaction();

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText =
                $"INSERT INTO {QualifiedTable()} (tick, schema_version, snapshot_json) VALUES (@tick, @version, @json)";
            command.Parameters.AddWithValue("tick", state.Tick);
            command.Parameters.AddWithValue("version", state.SchemaVersion);
            command.Parameters.AddWithValue("json", json);
            command.ExecuteNonQuery();
        }

        Prune(connection, transaction, state.Tick);

        transaction.Commit();
    }

    /// <summary>
    /// Keeps the newest <see cref="keepSnapshots"/> rows by <c>tick DESC</c> and deletes the rest, in the transaction
    /// that just wrote <paramref name="writtenTick"/>.
    ///
    /// <para>
    /// <b>The delete is a bound, not a sweep, and it deletes fewer rather than more when the journal is
    /// ambiguous.</b> The rows to keep are chosen first (<c>LIMIT @keep</c>), and the cut is the oldest <i>kept
    /// tick</i>, never a row position: rows sharing that tick on the boundary are kept whole. Every row at or above
    /// the tick just written is kept unconditionally, so neither the row this save wrote nor a newer row a
    /// concurrent save committed — the row <see cref="LoadLatest"/> would return — can be removed here, even if an
    /// out-of-order save put the new row below the bound. A save that finds nothing beyond the bound deletes
    /// nothing and says nothing.
    /// </para>
    /// </summary>
    private void Prune(NpgsqlConnection connection, NpgsqlTransaction transaction, long writtenTick)
    {
        // 0 is the documented escape hatch: keep every snapshot, prune nothing.
        if (keepSnapshots <= 0)
            return;

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            WITH kept AS (
                SELECT tick
                FROM {QualifiedTable()}
                ORDER BY tick DESC
                LIMIT @keep
            ),
            pruned AS (
                DELETE FROM {QualifiedTable()} doomed
                WHERE doomed.tick < @written_tick
                  AND doomed.tick < (SELECT min(tick) FROM kept)
                RETURNING doomed.tick
            )
            SELECT (SELECT count(*) FROM pruned), (SELECT min(tick) FROM kept)
            """;
        command.Parameters.AddWithValue("keep", keepSnapshots);
        command.Parameters.AddWithValue("written_tick", writtenTick);

        long prunedRows;
        long oldestKeptTick;
        using (var reader = command.ExecuteReader())
        {
            // The insert above guarantees at least one kept row, so a result row always exists.
            if (!reader.Read())
                return;

            prunedRows = reader.GetInt64(0);
            oldestKeptTick = reader.IsDBNull(1) ? writtenTick : reader.GetInt64(1);
        }

        if (prunedRows == 0)
            return;

        // One line per save that prunes, so the bound is observable: a line that stops appearing is a pruner that
        // stopped, and is not mistaken for a table that was never growing.
        logger?.LogInformation(
            "Snapshot retention (P4) removed {PrunedRows} row(s) from the snapshot journal and kept the newest {Keep}; "
            + "oldest tick kept {OldestKeptTick}, this save at tick {Tick}. Unpruned, the table grows ~18 MB/hour, "
            + "~430 MB/day.",
            prunedRows, keepSnapshots, oldestKeptTick, writtenTick);
    }

    public PersistedWorldState? LoadLatest()
    {
        EnsureInitialized();

        using var connection = dataSource.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT snapshot_json, schema_version FROM {QualifiedTable()} ORDER BY tick DESC LIMIT 1";
        using var reader = command.ExecuteReader();

        if (!reader.Read())
            return null;

        var json = reader.GetString(0);
        var schemaVersion = reader.GetInt32(1);

        // No upgrade path on purpose: schema 20 is not backward compatible with anything written
        // before it, and a converted save would be a different world pretending to be this one.
        // Refuse by name, with both versions, and tell the operator what to do about it.
        if (schemaVersion != PersistedWorldState.CurrentSchemaVersion)
            throw new SnapshotSchemaVersionException(schemaVersion);

        return JsonSerializer.Deserialize<PersistedWorldState>(json, JsonOptions);
    }

    /// <summary>Deletes every stored snapshot — a world reset scopes the journal to the new world.</summary>
    public void Clear()
    {
        EnsureInitialized();

        using var connection = dataSource.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"DELETE FROM {QualifiedTable()}";
        command.ExecuteNonQuery();
    }

    private void EnsureInitialized()
    {
        if (!initialized)
            throw new InvalidOperationException("Snapshot store is not initialized");
    }

    /// <summary>
    /// The snapshot table, qualified with Marten's schema so it sits beside the document tables.
    /// The schema name is validated before it reaches DDL; anything unsafe falls back to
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
