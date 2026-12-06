using System.Text.Json;
using System.Text.RegularExpressions;
using Marten;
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

    private bool initialized;

    public PostgresSnapshotStore(IDocumentStore documentStore, string connectionString)
    {
        this.documentStore = documentStore;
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
        await using var command = connection.CreateCommand();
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

        initialized = true;
    }

    public void Save(PersistedWorldState state)
    {
        EnsureInitialized();

        var json = JsonSerializer.Serialize(state, JsonOptions);

        using var connection = dataSource.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            $"INSERT INTO {QualifiedTable()} (tick, schema_version, snapshot_json) VALUES (@tick, @version, @json)";
        command.Parameters.AddWithValue("tick", state.Tick);
        command.Parameters.AddWithValue("version", state.SchemaVersion);
        command.Parameters.AddWithValue("json", json);
        command.ExecuteNonQuery();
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
