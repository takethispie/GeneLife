using Npgsql;

namespace Genelife.TestSupport;

/// <summary>
/// Owns the Postgres database the integration suite runs against (t_88ad0c28).
///
/// The PO asked for a <b>temporary</b> database. Previously the suite ran on a dedicated
/// <c>&lt;base&gt;_test</c> database that was created on first use and never dropped, so it
/// persisted and grew across runs; and the per-instance Marten schema teardown was best-effort
/// (a bare <c>catch { }</c>), so a failed or killed run silently left the schema behind. Both
/// defects are gone:
///
/// <list type="bullet">
/// <item><b>Default - genuinely temporary.</b> A database <c>genelife_test_&lt;guid&gt;</c>, unique
/// per test process, is created before the first store opens and <b>dropped (WITH FORCE)</b> when
/// the process exits. Nothing survives a completed run.</item>
/// <item><b>Opt-out - explicit persistent database.</b> <c>GENELIFE_TEST_POSTGRES</c> is used
/// verbatim (never dropped), and <c>GENELIFE_TEST_PERSIST_DB=1</c> keeps the old
/// <c>&lt;base&gt;_test</c> database alive between runs. Both are opt-in; the default is not
/// persistent.</item>
/// <item><b>Crash safety.</b> The temporary name is unique per process, so a killed run can never
/// be picked up by the next one. At startup each run <b>reconciles</b>: it drops any
/// <c>genelife_test_*</c> database with no live connection, and reaps the orphaned
/// <c>test_*</c>/<c>retention_*</c> schemas left in the base (dev) database and in the old dedicated
/// <c>&lt;base&gt;_test</c> database - so a crashed run cannot poison a later one.</item>
/// </list>
///
/// The suite disables xunit parallelism (<c>TestAssembly.cs</c>), so reconciliation never races a
/// sibling test in the same process. A concurrent second process is protected too: a temporary
/// database with a live connection is left alone, and the persistent <c>&lt;base&gt;_test</c>
/// database's schemas are only reaped when nothing is connected to it.
/// </summary>
public static class TestDatabase
{
    /// <summary>Prefix of the per-run temporary databases this class creates and owns.</summary>
    public const string TemporaryPrefix = "genelife_test_";

    /// <summary>
    /// Orphaned schemas are <c>test_&lt;guid&gt;</c> (per-factory Marten schema) or
    /// <c>retention_&lt;guid&gt;</c> (the retention test's own store). Matched tightly so a real
    /// schema named e.g. <c>test_data</c> is never dropped.
    /// </summary>
    private const string OrphanSchemaRegex = "^(test|retention)_[0-9a-f]{16,}$";

    private static readonly object Gate = new();

    private static string? connectionString;
    private static string? ownedDatabaseName;

    /// <summary>
    /// Connection string of the database the suite runs against. Resolving it for the first time
    /// reconciles leaked state and (on the default path) creates the per-run temporary database and
    /// schedules its removal.
    /// </summary>
    public static string ConnectionString => EnsureResolved();

    /// <summary>True when this run owns a temporary database that will be dropped on exit.</summary>
    public static bool IsTemporary
    {
        get
        {
            EnsureResolved();
            return ownedDatabaseName is not null;
        }
    }

    /// <summary>The database this run owns (temporary) or targets (persistent).</summary>
    public static string DatabaseName
    {
        get
        {
            EnsureResolved();
            return ownedDatabaseName
                ?? (connectionString is null ? "" : new NpgsqlConnectionStringBuilder(connectionString).Database ?? "");
        }
    }

    private static string EnsureResolved()
    {
        if (connectionString is not null)
            return connectionString;

        lock (Gate)
        {
            connectionString ??= Resolve();
            return connectionString;
        }
    }

    private static string Resolve()
    {
        var baseConnectionString = BaseConnectionString();

        // Reap leaked state from previous (possibly killed) runs before anything else touches the
        // server, so a stale schema or database can never be adopted by this run.
        Reconcile(baseConnectionString);

        var explicitConnection = Environment.GetEnvironmentVariable("GENELIFE_TEST_POSTGRES");
        if (!string.IsNullOrWhiteSpace(explicitConnection))
        {
            Warn($"GENELIFE_TEST_POSTGRES is set; using it verbatim as a persistent database (it will NOT be dropped): {Sanitize(explicitConnection!)}");
            return explicitConnection!;
        }

        var builder = new NpgsqlConnectionStringBuilder(baseConnectionString);
        var baseDatabase = builder.Database ?? "genelife_dev";

        if (IsTruthy(Environment.GetEnvironmentVariable("GENELIFE_TEST_PERSIST_DB")))
        {
            // Opt-out: the pre-existing dedicated database, created on first use and kept between runs.
            builder.Database = $"{baseDatabase}_test";
            EnsureDatabaseExists(builder);
            Warn($"GENELIFE_TEST_PERSIST_DB is set; using the persistent dedicated database '{builder.Database}' (it will NOT be dropped).");
            return builder.ConnectionString;
        }

        // Default: a genuinely temporary database, unique to this process, dropped on exit.
        builder.Database = $"{TemporaryPrefix}{Guid.NewGuid():N}";
        EnsureDatabaseExists(builder);
        ownedDatabaseName = builder.Database;
        ScheduleDropOnExit(builder.Database!);
        Info($"using temporary database '{builder.Database}' (unique per run; dropped on exit).");
        return builder.ConnectionString;
    }

    /// <summary>
    /// The base connection string the suite was configured with - the DATABASE the running
    /// simulation uses. The suite must never write into it (see <see cref="ConnectionString"/>).
    /// </summary>
    private static string BaseConnectionString() =>
        Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")
        ?? "Host=localhost;Port=5432;Database=genelife_dev;Username=genelife;Password=genelife";

    // ----- reaping / reconciliation ----------------------------------------------------------

    private static void Reconcile(string baseConnectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(baseConnectionString);
        var baseDatabase = builder.Database ?? "genelife_dev";

        // (a) Stale temporary databases from killed runs: no live connection => safe to drop.
        TryMaintenance(baseConnectionString, admin =>
        {
            foreach (var name in ListDatabases(admin, TemporaryPrefix))
            {
                if (HasLiveConnections(admin, name))
                    continue;
                DropDatabase(admin, name);
            }
        }, "temporary databases");

        // (b) Orphaned per-instance schemas in the base (dev) database - the suite never writes
        //     there (the simulation uses the public schema), so every matching schema is a leak by
        //     definition and safe to drop even while the dev app is connected.
        ReapOrphanSchemas(baseConnectionString, baseDatabase);

        // (c) ...and in the old dedicated <base>_test database, if it still exists. Guard: only
        //     reap it when no other session is connected, so a concurrent legacy run (whose live
        //     schema would look like an orphan) is never trampled.
        var testDatabase = $"{baseDatabase}_test";
        if (DatabaseExistsByName(baseConnectionString, testDatabase))
        {
            var live = LiveConnectionCount(baseConnectionString, testDatabase);
            if (live > 0)
                Warn($"skipped reaping orphans in '{testDatabase}': {live} live connection(s) - a run appears active; it will be reaped by a later run.");
            else
            {
                var testBuilder = new NpgsqlConnectionStringBuilder(baseConnectionString) { Database = testDatabase };
                ReapOrphanSchemas(testBuilder.ConnectionString, testDatabase);
            }
        }
    }

    private static long LiveConnectionCount(string baseConnectionString, string databaseName)
    {
        long count = 0;
        TryMaintenance(baseConnectionString, admin => count = ConnectionCount(admin, databaseName), $"connections to '{databaseName}'");
        return count;
    }

    private static long ConnectionCount(NpgsqlConnection admin, string databaseName)
    {
        using var command = admin.CreateCommand();
        command.CommandText = "SELECT count(*) FROM pg_stat_activity WHERE datname = @name";
        command.Parameters.AddWithValue("name", databaseName);
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static void ReapOrphanSchemas(string databaseConnectionString, string databaseName)
    {
        TryConnect(databaseConnectionString, connection =>
        {
            var orphans = ListOrphanSchemas(connection);
            if (orphans.Count == 0)
                return;
            foreach (var schema in orphans)
            {
                try
                {
                    using var drop = connection.CreateCommand();
                    drop.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
                    drop.ExecuteNonQuery();
                    Warn($"reaped orphaned schema '{schema}' left behind in database '{databaseName}' by a previous run.");
                }
                catch (Exception ex)
                {
                    Warn($"FAILED to drop orphaned schema '{schema}' in database '{databaseName}': {ex.Message}");
                }
            }
        }, $"orphan schemas in '{databaseName}'");
    }

    private static List<string> ListOrphanSchemas(NpgsqlConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT nspname FROM pg_namespace WHERE nspname ~ @pattern ORDER BY nspname";
        command.Parameters.AddWithValue("pattern", OrphanSchemaRegex);
        var names = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            names.Add(reader.GetString(0));
        return names;
    }

    private static List<string> ListDatabases(NpgsqlConnection admin, string prefix)
    {
        using var command = admin.CreateCommand();
        command.CommandText =
            "SELECT datname FROM pg_database WHERE datname LIKE @prefix ESCAPE '\\' ORDER BY datname";
        command.Parameters.AddWithValue("prefix", prefix.Replace("_", "\\_") + "%");
        var names = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var name = reader.GetString(0);
            // The prefix is 'genelife_test_' - never confuse it with the persistent '<base>_test'
            // (genelife_dev_test), which does not match this prefix.
            if (name.StartsWith(prefix, StringComparison.Ordinal))
                names.Add(name);
        }
        return names;
    }

    private static bool HasLiveConnections(NpgsqlConnection admin, string databaseName)
    {
        using var command = admin.CreateCommand();
        command.CommandText = "SELECT count(*) FROM pg_stat_activity WHERE datname = @name";
        command.Parameters.AddWithValue("name", databaseName);
        return Convert.ToInt64(command.ExecuteScalar()) > 0;
    }

    private static void DropDatabase(NpgsqlConnection admin, string databaseName)
    {
        try
        {
            using var drop = admin.CreateCommand();
            drop.CommandText = $"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)";
            drop.ExecuteNonQuery();
            Warn($"dropped stale temporary test database '{databaseName}' left behind by a killed run.");
        }
        catch (Exception ex)
        {
            Warn($"FAILED to drop stale temporary test database '{databaseName}': {ex.Message}");
        }
    }

    private static void TryMaintenance(string connectionString, Action<NpgsqlConnection> action, string what)
    {
        var admin = new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" };
        TryConnect(admin.ConnectionString, action, what);
    }

    /// <summary>Opens <paramref name="connectionString"/> verbatim (target database preserved) and
    /// runs <paramref name="action"/>. Any failure is logged, never swallowed.</summary>
    private static void TryConnect(string connectionString, Action<NpgsqlConnection> action, string what)
    {
        try
        {
            using var connection = new NpgsqlConnection(connectionString);
            connection.Open();
            action(connection);
        }
        catch (Exception ex)
        {
            // Server unreachable (unit-only run) or role without rights: leave the real connection
            // to report with its own message, but make the failure visible rather than silent.
            Warn($"could not reconcile {what} ({Sanitize(connectionString)}): {ex.Message}");
        }
    }

    // ----- create / drop ---------------------------------------------------------------------

    /// <summary>
    /// Creates <paramref name="target"/>'s database if it is missing, connecting through the
    /// <c>postgres</c> maintenance database. <c>CREATE DATABASE</c> cannot run inside a transaction,
    /// so the command is issued on its own (autocommit) connection.
    /// </summary>
    private static void EnsureDatabaseExists(NpgsqlConnectionStringBuilder target)
    {
        try
        {
            var admin = new NpgsqlConnectionStringBuilder(target.ConnectionString) { Database = "postgres" };
            using var connection = new NpgsqlConnection(admin.ConnectionString);
            connection.Open();

            using var exists = connection.CreateCommand();
            exists.CommandText = "SELECT 1 FROM pg_database WHERE datname = @name";
            exists.Parameters.AddWithValue("name", target.Database!);
            if (exists.ExecuteScalar() is not null)
                return;

            using var create = connection.CreateCommand();
            create.CommandText = $"CREATE DATABASE \"{target.Database}\"";
            create.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            Warn($"could not create test database '{target.Database}': {ex.Message}");
        }
    }

    private static bool DatabaseExistsByName(string connectionString, string databaseName)
    {
        try
        {
            var admin = new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" };
            using var connection = new NpgsqlConnection(admin.ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM pg_database WHERE datname = @name";
            command.Parameters.AddWithValue("name", databaseName);
            return command.ExecuteScalar() is not null;
        }
        catch
        {
            return false;
        }
    }

    private static void ScheduleDropOnExit(string databaseName)
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DropOwnedDatabase(databaseName);
    }

    /// <summary>
    /// Drops the temporary database this run owns. <c>DROP DATABASE</c> fails while any connection
    /// is open, so <c>WITH (FORCE)</c> terminates them; if that is unsupported the backends are
    /// drained explicitly. A failure is logged, never swallowed.
    /// </summary>
    private static void DropOwnedDatabase(string databaseName)
    {
        var builder = new NpgsqlConnectionStringBuilder(BaseConnectionString()) { Database = "postgres" };
        try
        {
            using var connection = new NpgsqlConnection(builder.ConnectionString);
            connection.Open();
            try
            {
                using var drop = connection.CreateCommand();
                drop.CommandText = $"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)";
                drop.ExecuteNonQuery();
            }
            catch (Exception forceEx)
            {
                // Older server: terminate the remaining backends, then drop without FORCE.
                Warn($"DROP ... WITH (FORCE) failed for temporary database '{databaseName}' ({forceEx.Message}); draining connections and retrying.");
                using var terminate = connection.CreateCommand();
                terminate.CommandText =
                    "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @name AND pid <> pg_backend_pid()";
                terminate.Parameters.AddWithValue("name", databaseName);
                terminate.ExecuteNonQuery();
                using var drop = connection.CreateCommand();
                drop.CommandText = $"DROP DATABASE IF EXISTS \"{databaseName}\"";
                drop.ExecuteNonQuery();
            }
        }
        catch (Exception ex)
        {
            Warn($"FAILED to drop temporary test database '{databaseName}' on exit: {ex.Message}. " +
                 "The next run will reap it at startup.");
        }
    }

    // ----- helpers ---------------------------------------------------------------------------

    private static bool IsTruthy(string? value) =>
        value is not null &&
        (value.Equals("1", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("yes", StringComparison.OrdinalIgnoreCase));

    private static string Sanitize(string connectionString)
    {
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(connectionString);
            if (!string.IsNullOrEmpty(builder.Password))
                builder.Password = "***";
            return builder.ConnectionString;
        }
        catch
        {
            return connectionString;
        }
    }

    /// <summary>
    /// Cleanup must be visible. A bare <c>catch { }</c> is exactly what hid the original leak, so
    /// every failed step names what it was trying to do.
    /// </summary>
    private static void Warn(string message) =>
        Console.Error.WriteLine($"[TestDatabase] {message}");

    private static void Info(string message)
    {
        Console.Out.WriteLine($"[TestDatabase] {message}");
        Console.Out.Flush();
    }
}
