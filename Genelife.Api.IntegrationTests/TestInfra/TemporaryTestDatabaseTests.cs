using Genelife.TestSupport;
using Npgsql;

namespace Genelife.UnitTests.TestInfra;

/// <summary>
/// Guards the contract the PO asked for (t_88ad0c28): the integration suite runs on a genuinely
/// TEMPORARY, per-run database - not a dedicated one - by default. If someone reintroduces the old
/// always-on <c>&lt;base&gt;_test</c> path as the default, this fails.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TemporaryTestDatabaseTests
{
    private static bool PersistentDatabaseExplicitlyRequested =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GENELIFE_TEST_POSTGRES")) ||
        IsTruthy(Environment.GetEnvironmentVariable("GENELIFE_TEST_PERSIST_DB"));

    [Fact]
    public void By_default_the_suite_uses_a_per_run_temporary_database_not_the_dev_database()
    {
        if (PersistentDatabaseExplicitlyRequested)
            return; // the persistent paths are an explicit, documented opt-out

        Assert.True(TestDatabase.IsTemporary, "the default test database must be temporary");
        Assert.StartsWith(TestDatabase.TemporaryPrefix, TestDatabase.DatabaseName);

        var test = new NpgsqlConnectionStringBuilder(TestApplicationFactory.TestConnectionString);

        // It is the temporary database we own, and it is never the base (dev) database.
        Assert.StartsWith(TestDatabase.TemporaryPrefix, test.Database);
        var baseDatabase = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")
            ?? "Host=localhost;Port=5432;Database=genelife_dev;Username=genelife;Password=genelife").Database;
        Assert.NotEqual(baseDatabase, test.Database);
    }

    private static bool IsTruthy(string? value) =>
        value is not null &&
        (value.Equals("1", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("yes", StringComparison.OrdinalIgnoreCase));
}
