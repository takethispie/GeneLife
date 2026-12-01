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
///
/// The DATABASE it runs against is owned by <see cref="TestDatabase"/> (t_88ad0c28): by default a
/// genuinely temporary <c>genelife_test_&lt;guid&gt;</c> database, unique per run and dropped on
/// exit - never the base (dev) database. The per-factory-instance Marten schema
/// (<c>test_&lt;guid&gt;</c>) is dropped on dispose, and a failure is now logged rather than
/// swallowed.
/// </summary>
public sealed class TestApplicationFactory : WebApplicationFactory<Program>
{
    public const string JwtKey = "integration-test-signing-key-0123456789abcdef";
    public const string AdminSecret = "integration-test-admin-secret";

    private readonly string schemaName = "test_" + Guid.NewGuid().ToString("N");
    private readonly string snapshotPath = Path.Combine(
        Path.GetTempPath(),
        $"genelife-tests-{Guid.NewGuid():N}.db");

    /// <summary>The database this run uses - temporary per-run by default (see <see cref="TestDatabase"/>).</summary>
    private static string ConnectionString => TestDatabase.ConnectionString;

    /// <summary>
    /// The connection string of the database the suite runs against, for tests that build their
    /// own Marten store on it instead of going through the hosted API.
    /// </summary>
    public static string TestConnectionString => TestDatabase.ConnectionString;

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
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[TestApplicationFactory] WARNING: could not delete snapshot file '{snapshotPath}': {ex.Message}");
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
        catch (Exception ex)
        {
            // Verified, not best-effort: a silently swallowed failure here is exactly what hid the
            // original leak (t_88ad0c28). Naming the schema makes an orphan visible.
            Console.Error.WriteLine(
                $"[TestApplicationFactory] WARNING: could not drop Marten schema '{schemaName}' " +
                $"from database '{TestDatabase.DatabaseName}': {ex.Message}");
        }
    }
}
