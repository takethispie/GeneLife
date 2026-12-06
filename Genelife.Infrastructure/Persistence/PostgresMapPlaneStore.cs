using System.Text.RegularExpressions;
using Marten;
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

    private bool initialized;

    public PostgresMapPlaneStore(IDocumentStore documentStore, string connectionString)
    {
        this.documentStore = documentStore;
        dataSource = NpgsqlDataSource.Create(connectionString);
    }

    /// <summary>
    /// Creates the plane table and its index if they are absent. The table is beside the Marten documents
    /// and shares their schema, so per-schema test isolation covers it for free; it is not a Marten-managed
    /// object because nothing queries inside it.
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

        initialized = true;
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

    public void Save(MapPlaneRecord plane)
    {
        ArgumentNullException.ThrowIfNull(plane);
        EnsureInitialized();

        using var connection = dataSource.OpenConnection();
        using var command = connection.CreateCommand();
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
