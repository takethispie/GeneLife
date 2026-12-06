using System.Globalization;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Genelife.Api.Persistence;

/// <summary>
/// The autovacuum policy for the tables this application rewrites on a cadence
/// (<c>docs/plans/event-sourced-world-state.md</c> §5, P4's "Postgres maintenance"). A <b>setting</b>, applied
/// where the stores are created, not a measurement: nothing here reads a table's size or its dead-tuple count.
///
/// <para>
/// <b>Why a policy is needed at all.</b> Two shapes of churn leave dead tuples behind:
/// </para>
/// <list type="bullet">
/// <item><description><b>Rewrites.</b> The projection documents are upserted every checkpoint cycle (~600 ticks,
/// ~30 s) — a few thousand rows each cycle — so every cycle leaves a dead version of every row it touched. The
/// snapshot and plane tables are rewritten the same way: a capture inserts a row and the retention prune deletes
/// the ones past the bound, and a terrain edit rewrites a plane row in place.</description></item>
/// <item><description><b>Deletes.</b> Retention deletes rows rather than updating them, and a deleted row's space
/// is not reusable until vacuum collects it. On a table whose rows are large — a capture is ~0.15 MB of TOASTed
/// JSON, a plane is ~10–20 MB of runs — a handful of dead rows is tens of megabytes of dead space.</description></item>
/// </list>
///
/// <para>
/// <b>Why the scale factor is the wrong knob for our two tables.</b> Autovacuum's default trigger is
/// <c>threshold + scale_factor × live_rows</c> (50 + 0.2 × rows). That is tuned for tables where rows are small
/// and numerous. <c>snapshots</c> holds five rows and <c>map_planes</c> holds two, so the default asks for ~51
/// dead tuples before it collects anything: on <c>map_planes</c> that is up to <b>~750 MB of dead plane</b> before
/// the first vacuum, and on <c>snapshots</c> ~7 MB of dead captures. So both are set <b>threshold-driven with the
/// scale factor at or near zero</b>: collect after a couple of dead rows, because a couple of dead rows is already
/// more than the table's live size.
/// </para>
///
/// <para>
/// <b>Why the document tables are set at the database level.</b> Those tables are Marten's (<c>mt_doc_*</c>), and
/// this repository's ruling is that nothing of ours reads or writes Marten's schema — not even a read — because it
/// moves between versions. Per-table storage parameters on them would be exactly that access. The database-wide
/// default is the one setting that reaches them without naming them, so it is what
/// <see cref="ApplyDatabaseDefaultAsync"/> sets; the per-table policies below override it where we own the table.
/// </para>
///
/// <para>
/// <b>How the setting reaches a database that already exists.</b> Both halves run on <b>every</b> start, not only
/// when a table is created: <c>ALTER TABLE … SET (…)</c> and <c>ALTER DATABASE … SET …</c> are idempotent, so a
/// store created against a database that predates this policy applies it on the next boot. Nothing has to be
/// migrated and no schema version moves.
/// </para>
///
/// <para>
/// <b>A failure is logged, not fatal.</b> A policy that cannot be applied must not stop a world from loading, so
/// every statement here is attempted and a <see cref="PostgresException"/> is logged as a warning <i>with the exact
/// statement to run</i>. That is the difference between "the policy is in force" and "the plan claims a policy that
/// is not in force", and the log is where an operator sees which one it is.
/// </para>
/// </summary>
internal static class PostgresAutovacuum
{
    /// <summary>
    /// One table's autovacuum policy. The vacuum numbers are the ones that matter; analyze is left near its
    /// default because these tables are looked up by primary key or by a single indexed column, so the planner has
    /// little to learn from them.
    /// </summary>
    internal readonly record struct TablePolicy(
        int VacuumThreshold,
        double VacuumScaleFactor,
        int AnalyzeThreshold,
        double AnalyzeScaleFactor);

    /// <summary>
    /// <c>snapshots</c>: five live rows, one insert and one delete per capture (~120/hour). Collect after 20 dead
    /// rows — ~10 minutes of captures, under 3 MB of dead payload — instead of the default ~51, which on this table
    /// is ~7 MB of dead captures and a quarter of an hour of it.
    /// </summary>
    internal static readonly TablePolicy Snapshots = new(
        VacuumThreshold: 20,
        VacuumScaleFactor: 0.02,
        AnalyzeThreshold: 50,
        AnalyzeScaleFactor: 0.1);

    /// <summary>
    /// <c>map_planes</c>: two live rows of ~10–20 MB each, rewritten in place on every accepted terrain edit and
    /// deleted by retention. A scale factor of zero means "collect after two dead rows", because two dead rows is
    /// already twice the table's live size; the default's ~51 would be hundreds of megabytes of dead planes.
    /// </summary>
    internal static readonly TablePolicy Planes = new(
        VacuumThreshold: 2,
        VacuumScaleFactor: 0.0,
        AnalyzeThreshold: 50,
        AnalyzeScaleFactor: 0.1);

    /// <summary>
    /// The database-wide default, which is what reaches Marten's document tables. Looser than the two above on
    /// purpose: those tables hold thousands of rows, so a scale factor does the work there, and this value also
    /// applies to <c>mt_events</c>, which is append-only between compactions and does not need collecting often.
    /// 5 % of a few thousand rows is a few hundred dead tuples — about one checkpoint cycle's worth of upserts.
    /// </summary>
    internal static readonly TablePolicy DatabaseDefault = new(
        VacuumThreshold: 100,
        VacuumScaleFactor: 0.05,
        AnalyzeThreshold: 100,
        AnalyzeScaleFactor: 0.1);

    /// <summary>
    /// Applies <paramref name="policy"/> to one table this application owns. <paramref name="qualifiedTable"/> is
    /// already quoted and schema-qualified by the caller (the same value its DDL uses); the policy values are
    /// compile-time constants, so they are formatted rather than parameterised — storage parameters are not
    /// expressions and cannot take a parameter.
    /// </summary>
    internal static async Task ApplyToTableAsync(
        NpgsqlConnection connection,
        string qualifiedTable,
        TablePolicy policy,
        ILogger? logger,
        CancellationToken ct)
    {
        var statement = $"""
            ALTER TABLE {qualifiedTable} SET (
                autovacuum_vacuum_threshold = {Number(policy.VacuumThreshold)},
                autovacuum_vacuum_scale_factor = {Number(policy.VacuumScaleFactor)},
                autovacuum_analyze_threshold = {Number(policy.AnalyzeThreshold)},
                autovacuum_analyze_scale_factor = {Number(policy.AnalyzeScaleFactor)}
            )
            """;

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = statement;
            await command.ExecuteNonQueryAsync(ct);

            logger?.LogInformation("Autovacuum policy (P4) applied to {Table}: {Statement}", qualifiedTable, statement);
        }
        catch (PostgresException ex)
        {
            logger?.LogWarning(
                ex,
                "Could not apply the autovacuum policy (P4) to {Table}; it keeps the server default. An operator "
                + "with ownership of the table runs: {Statement}",
                qualifiedTable,
                statement);
        }
    }

    /// <summary>
    /// Applies <see cref="DatabaseDefault"/> to the database this connection is open on, so the projection
    /// documents — Marten's tables, which nothing of ours may touch — inherit a stated policy instead of whatever
    /// the server happens to default to.
    ///
    /// <para>
    /// <b>It can fail, and a failure is not fatal.</b> <c>ALTER DATABASE … SET</c> needs the role to own the
    /// database; on a managed Postgres the application's role often does not. So the failure is logged as a warning
    /// with the exact statement to run, and startup continues: the two tables this application owns still carry
    /// their own policy, and the document tables keep the server default until an operator applies the statement.
    /// </para>
    /// </summary>
    internal static async Task ApplyDatabaseDefaultAsync(
        NpgsqlConnection connection,
        ILogger? logger,
        CancellationToken ct)
    {
        var database = connection.Database;
        if (string.IsNullOrWhiteSpace(database))
            return;

        // One statement per command, deliberately: each setting is independent and idempotent, so a role that can
        // set some of them keeps what it set, and the warning names the one that failed rather than the batch.
        foreach (var statement in DatabaseDefaultStatements(database))
        {
            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = statement;
                await command.ExecuteNonQueryAsync(ct);
            }
            catch (PostgresException ex)
            {
                logger?.LogWarning(
                    ex,
                    "Could not set the database-wide autovacuum policy (P4) on {Database}; the projection documents "
                    + "(Marten's tables, which this application does not touch) keep the server default. An operator "
                    + "with ownership of the database applies: {Statement}",
                    database,
                    statement);
                return;
            }
        }

        logger?.LogInformation(
            "Autovacuum policy (P4) applied to database {Database}: vacuum threshold {VacuumThreshold}, scale factor "
            + "{VacuumScaleFactor}, analyze threshold {AnalyzeThreshold}, analyze scale factor {AnalyzeScaleFactor}",
            database,
            DatabaseDefault.VacuumThreshold,
            DatabaseDefault.VacuumScaleFactor,
            DatabaseDefault.AnalyzeThreshold,
            DatabaseDefault.AnalyzeScaleFactor);
    }

    /// <summary>The exact statements <see cref="ApplyDatabaseDefaultAsync"/> runs, also quoted verbatim in a warning.</summary>
    private static IEnumerable<string> DatabaseDefaultStatements(string database)
    {
        var quoted = QuoteIdentifier(database);
        yield return $"ALTER DATABASE {quoted} SET autovacuum_vacuum_threshold = {Number(DatabaseDefault.VacuumThreshold)}";
        yield return $"ALTER DATABASE {quoted} SET autovacuum_vacuum_scale_factor = {Number(DatabaseDefault.VacuumScaleFactor)}";
        yield return $"ALTER DATABASE {quoted} SET autovacuum_analyze_threshold = {Number(DatabaseDefault.AnalyzeThreshold)}";
        yield return $"ALTER DATABASE {quoted} SET autovacuum_analyze_scale_factor = {Number(DatabaseDefault.AnalyzeScaleFactor)}";
    }

    /// <summary>
    /// A database name as a Postgres identifier: quoted, with any embedded quote doubled. The name comes from the
    /// connection rather than from configuration, but it still reaches DDL, so it is quoted rather than trusted —
    /// the same rule the stores' <c>QualifiedTable</c> follows for the schema.
    /// </summary>
    private static string QuoteIdentifier(string name) =>
        "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /// <summary>
    /// A policy value as SQL. Invariant culture on purpose: a comma decimal separator would turn
    /// <c>0.05</c> into <c>0,05</c> and the statement would not parse.
    /// </summary>
    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Number(double value) => value.ToString(CultureInfo.InvariantCulture);
}
