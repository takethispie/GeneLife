using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Genelife.TestSupport;

/// <summary>
/// Hosts the API for tests in an isolated Marten schema. The world snapshot is a table in that
/// same schema since P0, so one schema isolates both the documents and the snapshot. This prevents
/// projection deadlocks and stale documents leaking between test classes that run in parallel.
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

    private readonly string schemaName;
    private readonly bool cleanup;

    /// <summary>The default: a fresh schema, removed on dispose.</summary>
    public TestApplicationFactory()
        : this(schemaName: null, cleanup: true)
    {
    }

    /// <summary>
    /// A factory over caller-chosen storage, for tests that must <b>restart the process</b> and see the
    /// same Marten schema on the other side: construct the first host with
    /// <paramref name="cleanup"/>=<c>false</c>, dispose it, then construct the second over the same
    /// <paramref name="schemaName"/> with <c>cleanup</c>=<c>true</c>.
    /// </summary>
    private TestApplicationFactory(string? schemaName, bool cleanup)
    {
        this.schemaName = schemaName ?? "test_" + Guid.NewGuid().ToString("N");
        this.cleanup = cleanup;
    }

    /// <summary>
    /// A host over caller-chosen storage, for restart tests: the first host takes
    /// <paramref name="cleanup"/>=<c>false</c> and keeps its schema, the second takes the same
    /// schema with <c>cleanup</c>=<c>true</c>. A static factory rather than a public constructor because
    /// xUnit requires a single public constructor on an <c>IClassFixture</c>.
    /// </summary>
    public static TestApplicationFactory OverStorage(string schemaName, bool cleanup) =>
        new(schemaName, cleanup);

    /// <summary>The Marten schema this host uses - and, since P0, the snapshot table in it.</summary>
    public string SchemaName => schemaName;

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
        if (!disposing || !cleanup)
            return;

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
