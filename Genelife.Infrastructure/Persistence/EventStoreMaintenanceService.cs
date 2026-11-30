using System.Text.RegularExpressions;
using Marten;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Genelife.Api.Persistence;

/// <summary>
/// The event store's backstop (t_e2564c46). Two jobs, on one cadence:
///
/// <list type="number">
/// <item>GROWTH GUARD - sample the store and warn (rate and size) when it grows past the
/// configured budget. The PO's requirement is "never a database that big that fast", and
/// nothing observed the store before this: the 47 GB / 90M-row database was found by a human,
/// not by the system.</item>
/// <item>RETENTION - delete events older than the retention window in bounded batches, then
/// delete the streams left holding no events. A POLICY that runs unattended, not a one-off
/// delete.</item>
/// </list>
///
/// It is a backstop, not the fix: the primary volume fix is not event-sourcing per-tick derived
/// state (see <c>SimulationEngine.Tick</c>). Nothing here is required for correctness - the
/// projections are inline and no stream is ever reconstituted - so an unreachable database just
/// logs and retries.
/// </summary>
public sealed partial class EventStoreMaintenanceService : BackgroundService
{
    private readonly IDocumentStore documentStore;
    private readonly NpgsqlDataSource dataSource;
    private readonly EventStoreMaintenanceOptions options;
    private readonly TimeProvider time;
    private readonly ILogger<EventStoreMaintenanceService>? logger;

    private EventStoreGrowthSample? previous;

    /// <summary>
    /// The sweep owns its own connection pool rather than taking one from the container: an
    /// <see cref="NpgsqlDataSource"/> registered as a DI singleton is resolved by the host's own
    /// infrastructure, and disposing it at shutdown races the event writer's final flush
    /// ("Cannot access a disposed object: Npgsql.PoolingDataSource"). Owning it keeps the sweep's
    /// connections out of every other component's disposal path.
    /// </summary>
    public EventStoreMaintenanceService(
        IDocumentStore documentStore,
        string connectionString,
        IOptions<EventStoreMaintenanceOptions> options,
        TimeProvider time,
        ILogger<EventStoreMaintenanceService>? logger = null)
    {
        this.documentStore = documentStore;
        dataSource = NpgsqlDataSource.Create(connectionString);
        this.options = options.Value;
        this.time = time;
        this.logger = logger;
    }

    /// <summary>The most recent growth verdict, for the admin surface and tests.</summary>
    public EventStoreGrowthAssessment? LastAssessment { get; private set; }

    /// <summary>The most recent raw sample, for the admin surface and tests.</summary>
    public EventStoreGrowthSample? LatestSample { get; private set; }

    /// <summary>Events removed by the most recent sweep.</summary>
    public long LastSweepDeletedEvents { get; private set; }

    /// <summary>Emptied streams removed by the most recent sweep.</summary>
    public long LastSweepDeletedStreams { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            logger?.LogInformation("Event store maintenance is disabled; the store will not be pruned");
            return;
        }

        // Prime the rate so the very first sweep can already judge growth rather than waiting
        // two intervals for a delta.
        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(stoppingToken);
            await SampleAsync(connection, applyGuard: false, stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "Event store maintenance could not take its opening sample");
        }

        var interval = TimeSpan.FromMinutes(Math.Max(1, options.SweepMinutes));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, time, stoppingToken);
                await SweepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Event store maintenance sweep failed");
            }
        }
    }

    /// <summary>
    /// Applies one sweep immediately. Exposed so the policy can be exercised without waiting on
    /// the background cadence.
    /// </summary>
    public Task SweepOnceAsync(CancellationToken cancellationToken = default) =>
        SweepAsync(cancellationToken);

    private async Task SweepAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);

        await SampleAsync(connection, applyGuard: true, cancellationToken);

        var deletedEvents = await DeleteOldEventsAsync(connection, cancellationToken);
        var deletedStreams = deletedEvents > 0
            ? await DeleteEmptyStreamsAsync(connection, cancellationToken)
            : 0;

        LastSweepDeletedEvents = deletedEvents;
        LastSweepDeletedStreams = deletedStreams;

        if (deletedEvents > 0 || deletedStreams > 0)
        {
            logger?.LogInformation(
                "Event store retention: removed {Events} event(s) older than {Days} day(s) and {Streams} emptied stream(s)",
                deletedEvents,
                options.RetentionDays,
                deletedStreams);
        }
    }

    private async Task SampleAsync(NpgsqlConnection connection, bool applyGuard, CancellationToken cancellationToken)
    {
        var count = await FetchEventCountAsync(connection, cancellationToken);
        var current = new EventStoreGrowthSample(count, time.GetUtcNow());
        LatestSample = current;

        if (applyGuard && previous is { } sample && sample.At < current.At)
        {
            var assessment = EventStoreGrowthGuard.Evaluate(sample, current, options);
            LastAssessment = assessment;

            if (assessment.RateExceeded)
            {
                logger?.LogWarning(
                    "Event store growth GUARD: {Rate:F0} events/min exceeds the {Budget}/min budget ({Count} rows in the store)",
                    assessment.EventsPerMinute,
                    options.MaxEventsPerMinute,
                    assessment.EventCount);
            }

            if (assessment.SizeExceeded)
            {
                logger?.LogWarning(
                    "Event store size GUARD: {Count} rows exceeds the {Ceiling} row ceiling",
                    assessment.EventCount,
                    options.MaxEvents);
            }
        }

        previous = current;
    }

    /// <summary>
    /// Reads the row count straight from the event table rather than through Marten's
    /// <c>FetchEventStoreStatistics</c>, which reports the sequence high-water mark - a value that
    /// never falls and would read the store as permanently full once retention had pruned it.
    /// </summary>
    private async Task<long> FetchEventCountAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {Qualified("mt_events")}";
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is long count ? count : Convert.ToInt64(value);
    }

    private async Task<long> DeleteOldEventsAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (options.RetentionDays <= 0)
            return 0;

        var cutoff = time.GetUtcNow() - TimeSpan.FromDays(options.RetentionDays);
        var table = Qualified("mt_events");
        var batch = Math.Max(1, options.DeleteBatchSize);

        var total = 0L;
        while (total < options.MaxDeletesPerSweep)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                DELETE FROM {table}
                WHERE seq_id IN (
                    SELECT seq_id FROM {table}
                    WHERE timestamp < @cutoff
                    ORDER BY seq_id
                    LIMIT @batch
                )
                """;
            command.Parameters.AddWithValue("cutoff", cutoff);
            command.Parameters.AddWithValue("batch", batch);

            var deleted = await command.ExecuteNonQueryAsync(cancellationToken);
            total += deleted;
            if (deleted < batch)
                break;
        }

        return total;
    }

    /// <summary>
    /// Removes streams left with no events. Before the per-type stream change every event had its
    /// own stream, which is what made the streams table 12 GB beside 35 GB of events; this bounds
    /// it on a legacy database too.
    /// </summary>
    private async Task<long> DeleteEmptyStreamsAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var cutoff = time.GetUtcNow() - TimeSpan.FromDays(options.RetentionDays);
        var streams = Qualified("mt_streams");
        var events = Qualified("mt_events");
        var batch = Math.Max(1, options.DeleteBatchSize);

        var total = 0L;
        while (total < options.MaxDeletesPerSweep)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                DELETE FROM {streams}
                WHERE id IN (
                    SELECT s.id FROM {streams} AS s
                    WHERE s.timestamp < @cutoff
                      AND NOT EXISTS (SELECT 1 FROM {events} AS e WHERE e.stream_id = s.id)
                    LIMIT @batch
                )
                """;
            command.Parameters.AddWithValue("cutoff", cutoff);
            command.Parameters.AddWithValue("batch", batch);

            var deleted = await command.ExecuteNonQueryAsync(cancellationToken);
            total += deleted;
            if (deleted < batch)
                break;
        }

        return total;
    }

    /// <summary>Qualifies a Marten table name with the configured schema, refusing anything unsafe for DDL.</summary>
    private string Qualified(string table)
    {
        var schema = documentStore.Options.DatabaseSchemaName;
        if (string.IsNullOrWhiteSpace(schema) || !SchemaName().IsMatch(schema))
        {
            schema = "public";
        }

        return $"\"{schema}\".\"{table}\"";
    }

    public override void Dispose()
    {
        dataSource.Dispose();
        base.Dispose();
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex SchemaName();
}
