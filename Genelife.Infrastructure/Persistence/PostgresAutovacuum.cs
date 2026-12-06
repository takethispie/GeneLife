using System.Globalization;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Genelife.Api.Persistence;

/// <summary>
/// The autovacuum policy for the two tables this application owns and rewrites on a cadence
/// (<c>docs/plans/event-sourced-world-state.md</c> §5, P4's "Postgres maintenance"). A <b>setting</b>, applied
/// where the stores are created, not a measurement: nothing here reads a table's size or its dead-tuple count.
///
/// <para>
/// <b>Why a policy is needed at all.</b> Two shapes of churn leave dead tuples behind:
/// </para>
/// <list type="bullet">
/// <item><description><b>Rewrites.</b> The snapshot and plane tables are rewritten on a cadence: a capture inserts
/// a row and the retention prune deletes the ones past the bound, and a terrain edit rewrites a plane row in
/// place.</description></item>
/// <item><description><b>Deletes.</b> Retention deletes rows rather than updating them, and a deleted row's space
/// is not reusable until vacuum collects it. On a table whose rows are large — a capture is ~0.15 MB of TOASTed
/// JSON, a plane is ~10–20 MB of runs — a handful of dead rows is tens of megabytes of dead space.</description></item>
/// </list>
///
/// <para>
/// <b>Why the scale factor is the wrong knob for these two tables.</b> Autovacuum's default trigger is
/// <c>threshold + scale_factor × live_rows</c> (50 + 0.2 × rows). That is tuned for tables where rows are small
/// and numerous. <c>snapshots</c> holds five rows and <c>map_planes</c> holds two, so the default asks for ~51
/// dead tuples before it collects anything: on <c>map_planes</c> that is up to <b>~750 MB of dead plane</b> before
/// the first vacuum, and on <c>snapshots</c> ~7 MB of dead captures. So both are set <b>threshold-driven with the
/// scale factor at or near zero</b>: collect after a couple of dead rows, because a couple of dead rows is already
/// more than the table's live size.
/// </para>
///
/// <para>
/// <b>What this cannot reach, and does not pretend to.</b> The projection documents are Marten's (<c>mt_doc_*</c>),
/// and this repository's ruling is that nothing of ours reads or writes Marten's schema — not even a read — because
/// it moves between versions. Per-table storage parameters on them would be exactly that access, and a
/// database-wide <c>ALTER DATABASE … SET autovacuum_…</c> is <b>not</b> an alternative: those GUCs are SIGHUP
/// context, so Postgres refuses them at database and role level outright (<c>parameter "autovacuum_vacuum_threshold"
/// cannot be changed now</c>), which is why no such statement ships here. The document tables therefore keep the
/// <b>server default</b>, and the plan says so (§5, P4 (3)) together with the one place an operator can change it —
/// the server configuration (<c>postgresql.conf</c>, or <c>-c</c> flags on the container command). Nothing in this
/// file, and nothing in the plan, claims a policy was applied to them.
/// </para>
///
/// <para>
/// <b>How the setting reaches a database that already exists.</b> <c>ALTER TABLE … SET (…)</c> runs on <b>every</b>
/// start, not only when a table is created, and it is idempotent — so a store created against a database that
/// predates this policy applies it on the next boot. Nothing has to be migrated and no schema version moves.
/// </para>
///
/// <para>
/// <b>A failure is logged, not fatal, and the instruction is reachable.</b> A table we own that we cannot alter
/// (the role that runs the application is not its owner) is a real misconfiguration, so it is logged as a warning
/// <i>with the exact statement to run</i> — and that statement can succeed, because <c>ALTER TABLE … SET (…)</c> is
/// a per-table storage parameter, not a SIGHUP GUC. A policy that cannot be applied must not stop a world from
/// loading, so startup continues; the log is where an operator sees which of the two it is.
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
    /// A policy value as SQL. Invariant culture on purpose: a comma decimal separator would turn
    /// <c>0.05</c> into <c>0,05</c> and the statement would not parse.
    /// </summary>
    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Number(double value) => value.ToString(CultureInfo.InvariantCulture);
}
