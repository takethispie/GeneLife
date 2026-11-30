using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Genelife.TestSupport;

/// <summary>
/// Hosts the API for tests in an isolated Marten schema and SQLite snapshot file.
/// This prevents projection deadlocks and stale documents leaking between test
/// classes that run in parallel.
/// </summary>
public sealed class TestApplicationFactory : WebApplicationFactory<Program>
{
    public const string JwtKey = "integration-test-signing-key-0123456789abcdef";
    public const string AdminSecret = "integration-test-admin-secret";

    private readonly string schemaName = "test_" + Guid.NewGuid().ToString("N");
    private readonly string snapshotPath = Path.Combine(
        Path.GetTempPath(),
        $"genelife-tests-{Guid.NewGuid():N}.db");

    /// <summary>
    /// The base connection string the suite was configured with. This is the DATABASE the
    /// running simulation uses, and the suite must not write into it (see <see cref="ConnectionString"/>).
    /// </summary>
    private static string BaseConnectionString =>
        Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")
        ?? "Host=localhost;Port=5432;Database=genelife_dev;Username=genelife;Password=genelife";

    /// <summary>
    /// The database the integration suite actually runs against. It is deliberately NEVER the base
    /// (dev) database: the suite creates worlds, which appends to <c>mt_events</c>, so a suite
    /// sharing the simulation's database both inflates the store being measured and reads a store
    /// another process is concurrently mutating - neither measurable nor reproducible (t_e2564c46).
    /// It lands on <c>&lt;base&gt;_test</c>, created on first use, or on <c>GENELIFE_TEST_POSTGRES</c>
    /// verbatim when that is set. Marten schemas inside the test database are still
    /// per-factory-instance and dropped on dispose, so a run leaves nothing behind.
    /// </summary>
    private static string ConnectionString => ResolvedTestConnectionString.Value;

    /// <summary>
    /// The resolved connection string of the dedicated test database, for tests that build their
    /// own Marten store on it instead of going through the hosted API.
    /// </summary>
    public static string TestConnectionString => ConnectionString;

    private static readonly Lazy<string> ResolvedTestConnectionString = new(ResolveTestConnectionString);

    private static string ResolveTestConnectionString()
    {
        var explicitTest = Environment.GetEnvironmentVariable("GENELIFE_TEST_POSTGRES");
        if (!string.IsNullOrWhiteSpace(explicitTest))
            return explicitTest!;

        var builder = new NpgsqlConnectionStringBuilder(BaseConnectionString);
        builder.Database = $"{builder.Database}_test";
        EnsureDatabaseExists(builder);
        return builder.ConnectionString;
    }

    /// <summary>
    /// Creates the dedicated test database if it is missing, connecting through the <c>postgres</c>
    /// maintenance database. Best effort: a role without CREATEDB, or an unreachable server, is
    /// left for the real connection to report with its own message.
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
        catch
        {
            // Best effort - see the summary.
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("ConnectionStrings:Postgres", ConnectionString);
        builder.UseSetting("Marten:SchemaName", schemaName);
        builder.UseSetting("Persistence:DatabasePath", snapshotPath);
        // A world creation now writes a populated world (t_2f5f2dff): the event writer
        // and the shutdown save both go through the document write coordinator, and on
        // a loaded machine they can outlast the host's default shutdown budget. The
        // host is torn down between test classes, so give it the time to finish rather
        // than disposing the store under an in-flight write.
        builder.ConfigureServices(services =>
            services.Configure<HostOptions>(options =>
                options.ShutdownTimeout = TimeSpan.FromSeconds(60)));
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = ConnectionString,
                ["Marten:SchemaName"] = schemaName,
                ["Persistence:DatabasePath"] = snapshotPath,
                ["Auth:Jwt:Issuer"] = "genelife-tests",
                ["Auth:Jwt:Audience"] = "genelife-tests",
                ["Auth:Jwt:Key"] = JwtKey,
                ["Auth:Jwt:AdminSecret"] = AdminSecret,
                ["Auth:Jwt:TokenLifetimeMinutes"] = "60",
                ["Logging:LogLevel:Default"] = "Warning",
                ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning"
            });
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing)
            return;

        try
        {
            if (File.Exists(snapshotPath))
                File.Delete(snapshotPath);
        }
        catch
        {
            // Test cleanup best effort.
        }

        try
        {
            var builder = new NpgsqlConnectionStringBuilder(ConnectionString);
            using var connection = new NpgsqlConnection(builder.ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE";
            command.ExecuteNonQuery();
        }
        catch
        {
            // The database may be unavailable in a unit-only run.
        }
    }
}
