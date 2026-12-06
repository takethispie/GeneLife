using Genelife.Api.Models;
using Genelife.Messages.Events;
using Marten;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Genelife.Api.Services;

/// <summary>
/// The last compaction pass, as a value. This is the health surface P0c's alarm was replaced by
/// (<c>docs/plans/event-sourced-world-state.md</c> §4.0): "compaction not running" is the failure that puts
/// the log back on its unbounded path, so a pass has to say what it did rather than succeed silently.
/// </summary>
public sealed record StreamCompactionReport(
    DateTimeOffset At,
    long BoundaryTick,
    long WatermarkTick,
    int CompactedStreams,
    long DeletedEvents,
    int SkippedStreams,
    string? SkipReason,
    bool Failed = false)
{
    public static StreamCompactionReport None { get; } =
        new(DateTimeOffset.MinValue, 0, 0, 0, 0, 0, "no pass has run");
}

/// <summary>
/// Holds the latest <see cref="StreamCompactionReport"/>. Registered as a singleton so an operator surface
/// (a status route, a metric exporter) can read the alarm without this service owning a read model; today
/// the same numbers are also logged on every pass.
/// </summary>
public sealed class StreamCompactionHealth
{
    private readonly object gate = new();
    private StreamCompactionReport current = StreamCompactionReport.None;

    public StreamCompactionReport Current
    {
        get { lock (gate) return current; }
    }

    internal void Report(StreamCompactionReport report)
    {
        lock (gate) current = report;
    }
}

/// <summary>
/// Stream compaction (P3, <c>docs/plans/event-sourced-world-state.md</c> §4): once per in-game month, at the
/// month boundary, retire the events whose state is already durable in a projection document.
///
/// <para>
/// <b>The mechanism is watermark-and-delete, not Marten's <c>Compacted&lt;T&gt;</c>.</b> A document is
/// already the snapshot this design loads from: the loader reads documents and no stream is reconstituted.
/// Registering an aggregator and a <c>Compacted&lt;T&gt;</c> per aggregate would keep a second copy of every
/// aggregate's state beside the document it duplicates, and Marten 9.62 offers no public way to stamp
/// <c>mt_streams.compacted_version</c> without that snapshot
/// (<c>RecordCompactionWatermarkOperation</c> is internal, and <c>CompactStreamAsync</c> resolves an
/// aggregate type and a registered aggregator). So the document <i>is</i> the snapshot, the watermark is
/// written to the column Marten already uses, and the covered events are deleted:
/// </para>
///
/// <code>
///   UPDATE mt_streams SET compacted_version = @v WHERE id = @stream
///   DELETE FROM mt_events WHERE stream_id = @stream AND version &lt;= @v
/// </code>
///
/// <para>
/// <b>What it refuses to delete.</b> The stream set is driven by the documents, so a stream with no document
/// is never compacted — it is counted and logged, and the log grows while the world stays loadable. The world
/// stream is stricter because a checkpoint is state about many aggregates at once: it is retired only up to
/// the highest checkpoint tick <b>every living genos document has folded</b>
/// (<c>min(CheckpointTick)</c> over living genoses), capped at the boundary being compacted. A living genos
/// with <c>CheckpointTick == 0</c> is exempt because it was created after the last checkpoint and therefore
/// was not in it.
/// </para>
///
/// <para>
/// <b>Off the tick thread.</b> This is a <see cref="BackgroundService"/>: it polls the engine's clock, and
/// when a month boundary has passed and the month's save has had time to run (two checkpoint intervals of
/// grace, i.e. one save cadence), it does the store work on this thread. The tick loop only ever has its
/// clock read.
/// </para>
/// </summary>
public sealed class StreamCompactionService : BackgroundService
{
    /// <summary>How often the world's clock is checked. Cheap: a read lock and an integer compare.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

    /// <summary>Streams per delete/watermark round trip. Keeps each transaction short so appends are not blocked.</summary>
    private const int BatchSize = 200;

    /// <summary>Marten's alias for <see cref="WorldCheckpoint"/> in <c>mt_events.type</c>.</summary>
    private const string WorldCheckpointEventType = "world_checkpoint";

    /// <summary>
    /// Grace after the boundary before a pass starts: two checkpoint intervals (1 200 ticks = 60 real
    /// seconds at 20 ticks/s), which is longer than the periodic save's 30 s cadence, so the month's save
    /// has run. The checkpoint at the boundary itself is a multiple of 600 and is already folded.
    /// </summary>
    private static readonly long BoundaryGraceTicks = 2 * SimulationCheckpoint.IntervalTicks;

    private readonly SimulationEngine engine;
    private readonly IDocumentStore documentStore;
    private readonly NpgsqlDataSource dataSource;
    private readonly StreamCompactionHealth health;
    private readonly ILogger<StreamCompactionService>? logger;

    /// <summary>-1 means "not resolved from the store yet"; 0 means "never compacted".</summary>
    private long lastCompactedBoundary = -1;

    private bool overdueWarned;
    private bool storeWarningLogged;

    public StreamCompactionService(
        SimulationEngine engine,
        IDocumentStore documentStore,
        string connectionString,
        StreamCompactionHealth health,
        ILogger<StreamCompactionService>? logger = null)
    {
        this.engine = engine;
        this.documentStore = documentStore;
        this.health = health;
        this.logger = logger;

        // Own the pool: this is a singleton disposed with the host, and it must not share the document
        // store's connections. Creating the data source does not connect.
        dataSource = NpgsqlDataSource.Create(connectionString);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the host finish starting — Marten's schema check and the world's restore — before touching
        // the store. This service is maintenance; it has nothing to do until a world is running.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // A failed pass is not silent: it is the alarm. The log keeps growing until the next attempt
                // at the next month boundary, so say so with the failure.
                if (!storeWarningLogged)
                {
                    storeWarningLogged = true;
                    logger?.LogWarning(
                        ex,
                        "Stream compaction pass failed; the event log grows unbounded until a pass completes");
                }
                else
                {
                    logger?.LogDebug(ex, "Stream compaction retry failed");
                }

                health.Report(health.Current with
                {
                    At = DateTimeOffset.UtcNow,
                    Failed = true,
                    SkipReason = $"{ex.GetType().Name}: {ex.Message}"
                });
            }

            try
            {
                await Task.Delay(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task PollAsync(CancellationToken ct)
    {
        if (!engine.IsRunning)
            return;

        var clock = engine.Clock;
        var tick = engine.CurrentTick;
        var month = clock.TicksPerMonth;
        if (month <= 0)
            return;

        if (lastCompactedBoundary < 0)
            lastCompactedBoundary = await ResolveLastCompactedBoundaryAsync(month, ct);

        // The policy is the clock's own definition of a boundary (SimulationClock.IsMonthBoundary): the pass
        // is anchored to a month multiple, not to a fixed real-time interval, so a pacing change moves it with
        // the calendar.
        var boundary = (tick / month) * month;
        if (boundary <= 0 || !clock.IsMonthBoundary(boundary))
            return;

        // Overdue: a whole month has passed since the last boundary a pass completed, so the log is already
        // holding more than the one month the design budgeted for. Warn once per episode.
        if (!overdueWarned && tick - Math.Max(lastCompactedBoundary, 0) >= 2L * month)
        {
            overdueWarned = true;
            var monthsBehind = (tick - Math.Max(lastCompactedBoundary, 0)) / (double)month;
            logger?.LogWarning(
                "STREAM COMPACTION OVERDUE: the last compacted month boundary is tick {LastBoundary} and the " +
                "world is at tick {Tick} ({MonthsBehind:F1} in-game months later). The event log is growing " +
                "without bound until a pass completes (docs/plans/event-sourced-world-state.md §4).",
                lastCompactedBoundary, tick, monthsBehind);
        }

        if (boundary <= lastCompactedBoundary)
            return;
        if (tick < boundary + BoundaryGraceTicks)
            return;

        await RunPassAsync(boundary, ct);
        lastCompactedBoundary = boundary;
        overdueWarned = false;
        storeWarningLogged = false;
    }

    private async Task RunPassAsync(long boundary, CancellationToken ct)
    {
        var report = await CompactAsync(boundary, ct);
        health.Report(report);

        if (report.SkippedStreams > 0)
        {
            logger?.LogWarning(
                "Stream compaction at the in-game month boundary tick {Boundary} skipped {Skipped} aggregate(s) " +
                "whose document is missing or not current ({Reason}). Their events stay in the log; the world " +
                "stays loadable.",
                report.BoundaryTick, report.SkippedStreams, report.SkipReason ?? "no reason recorded");
        }

        logger?.LogInformation(
            "Stream compaction (P3) at the in-game month boundary tick {Boundary}: compacted {Streams} stream(s), " +
            "deleted {Events} event(s), watermark tick {Watermark}. Refused/skipped: {Skipped} aggregate(s){Reason}.",
            report.BoundaryTick, report.CompactedStreams, report.DeletedEvents, report.WatermarkTick,
            report.SkippedStreams, report.SkipReason is null ? string.Empty : " (" + report.SkipReason + ")");
    }

    /// <summary>
    /// The boundary of the last pass, recovered from the store so a restart does not lose it: the oldest
    /// checkpoint still present in the <c>world</c> stream is the first one after a compaction retired the
    /// rest, so one checkpoint interval before it is the boundary that was compacted, floored to a month.
    /// No checkpoints means nothing has been compacted.
    /// </summary>
    private async Task<long> ResolveLastCompactedBoundaryAsync(long month, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT min((data->>'Tick')::bigint)
            FROM mt_events
            WHERE stream_id = @stream AND type = @type
            """;
        command.Parameters.AddWithValue("stream", AggregateStreams.IdFor(AggregateStreams.WorldKey));
        command.Parameters.AddWithValue("type", WorldCheckpointEventType);

        var first = await command.ExecuteScalarAsync(ct);
        if (first is null or DBNull)
            return 0;

        var firstTick = Convert.ToInt64(first);
        if (firstTick <= SimulationCheckpoint.IntervalTicks)
            return 0;

        var lastRetired = firstTick - SimulationCheckpoint.IntervalTicks;
        return (lastRetired / month) * month;
    }

    private async Task<StreamCompactionReport> CompactAsync(long boundary, CancellationToken ct)
    {
        var at = DateTimeOffset.UtcNow;

        // 1. The documents are the authority. Every stream we are willing to compact is derived from a
        //    document that exists, so "the document must exist" is structural, not a check that can be
        //    forgotten. The genoses are kept too: the world stream's currentness test is read off them.
        var genoses = await QueryAsync<GenosDocument>(ct);
        var streams = new Dictionary<Guid, string>();
        foreach (var genos in genoses)
            streams[AggregateStreams.IdFor(AggregateStreams.Genos((ulong)genos.NetworkId))] = "genos";

        foreach (var household in await QueryAsync<HouseholdDocument>(ct))
            streams[AggregateStreams.IdFor(AggregateStreams.Household((ulong)household.NetworkId))] = "household";

        foreach (var unit in await QueryAsync<HousingUnitDocument>(ct))
            streams[AggregateStreams.IdFor(AggregateStreams.Unit((ulong)unit.NetworkId))] = "unit";

        foreach (var company in await QueryAsync<CompanyDocument>(ct))
            streams[AggregateStreams.IdFor(AggregateStreams.Company((ulong)company.NetworkId))] = "company";

        foreach (var trust in await QueryAsync<TrustDocument>(ct))
            streams[AggregateStreams.IdFor(AggregateStreams.Trust((ulong)trust.TrustNetworkId))] = "trust";

        foreach (var player in await QueryAsync<PlayerDocument>(ct))
            if (!string.IsNullOrWhiteSpace(player.Id))
                streams[AggregateStreams.IdFor(AggregateStreams.Player(player.Id))] = "player";

        foreach (var invitation in await QueryAsync<FamilyInvitationDocument>(ct))
            if (invitation.Id != Guid.Empty)
                streams[AggregateStreams.IdFor(AggregateStreams.FamilyInvitation(invitation.Id))] = "family-invitation";

        // 2. Read the watermarks that already exist, so a pass never re-deletes nor regresses one.
        var lastVersions = new Dictionary<Guid, long>();
        var compactedVersions = new Dictionary<Guid, long>();
        long unattributedEvents = 0;
        var unattributedStreams = 0;

        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id, version, coalesce(compacted_version, 0) FROM mt_streams";
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetGuid(0);
                lastVersions[id] = reader.GetInt64(1);
                compactedVersions[id] = reader.GetInt64(2);
            }
        }

        var toCompact = new List<(Guid StreamId, long Version)>();
        var unattributed = new List<Guid>();
        foreach (var (streamId, version) in lastVersions)
        {
            if (streamId == AggregateStreams.IdFor(AggregateStreams.WorldKey))
                continue;

            if (streams.ContainsKey(streamId))
            {
                if (version > compactedVersions[streamId])
                    toCompact.Add((streamId, version));
                continue;
            }

            unattributed.Add(streamId);
        }

        if (unattributed.Count > 0)
        {
            unattributedStreams = unattributed.Count;
            await using var countCommand = connection.CreateCommand();
            countCommand.CommandText = "SELECT count(*) FROM mt_events WHERE stream_id = ANY(@ids)";
            countCommand.Parameters.AddWithValue("ids", unattributed.ToArray());
            unattributedEvents = Convert.ToInt64(await countCommand.ExecuteScalarAsync(ct) ?? 0L);
        }

        // 3. The world stream: only up to the checkpoint every living genos document has folded.
        var world = await CompactWorldAsync(connection, boundary, genoses, ct);

        // 4. Per-aggregate streams: the document is the snapshot, so its whole committed history is covered.
        long deleted = 0;
        var compacted = 0;
        foreach (var chunk in toCompact.Chunk(BatchSize))
        {
            deleted += await DeleteUpToAsync(connection, chunk, ct);
            compacted += chunk.Length;
        }

        var skipped = unattributedStreams + (world.Skipped ? 1 : 0);
        var reasons = new List<string>();
        if (unattributedStreams > 0)
            reasons.Add($"{unattributedStreams} stream(s) with no document ({unattributedEvents} event(s))");
        if (world.Skipped && world.Reason is not null)
            reasons.Add(world.Reason);

        return new StreamCompactionReport(
            at,
            boundary,
            world.WatermarkTick,
            compacted + (world.Compacted ? 1 : 0),
            deleted + world.DeletedEvents,
            skipped,
            reasons.Count == 0 ? null : string.Join("; ", reasons));
    }

    private async Task<(bool Compacted, bool Skipped, long WatermarkTick, long DeletedEvents, string? Reason)>
        CompactWorldAsync(
            NpgsqlConnection connection,
            long boundary,
            IReadOnlyList<GenosDocument> genoses,
            CancellationToken ct)
    {
        var worldId = AggregateStreams.IdFor(AggregateStreams.WorldKey);

        // The currentness test, stated as arithmetic: a checkpoint at tick C carries the volatile state of
        // every genos alive at C. It is safe to retire up to C only when every living genos document has
        // folded a checkpoint at or after C. A living genos with CheckpointTick == 0 has folded none, so it
        // was created after the last checkpoint and was not in C — that is the one exemption.
        long minFoldedCheckpoint = long.MaxValue;
        var living = 0;
        foreach (var genos in genoses)
        {
            if (genos.IsDead)
                continue;

            living++;
            if (genos.CheckpointTick > 0 && genos.CheckpointTick < minFoldedCheckpoint)
                minFoldedCheckpoint = genos.CheckpointTick;
        }

        if (living == 0)
            return (false, true, 0, 0, "the world has no living genos document to prove the checkpoint is durable");

        if (minFoldedCheckpoint == long.MaxValue)
            return (false, true, 0, 0, "no living genos document has folded a checkpoint");

        var watermarkTick = Math.Min(boundary, minFoldedCheckpoint);

        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT coalesce(max(version), 0)
            FROM mt_events
            WHERE stream_id = @stream AND type = @type
              AND coalesce((data->>'Tick')::bigint, (data->>'tick')::bigint) <= @tick
            """;
        command.Parameters.AddWithValue("stream", worldId);
        command.Parameters.AddWithValue("type", WorldCheckpointEventType);
        command.Parameters.AddWithValue("tick", watermarkTick);

        var version = Convert.ToInt64(await command.ExecuteScalarAsync(ct) ?? 0L);
        if (version <= 0)
            return (false, true, watermarkTick, 0, "no world checkpoint at or before the boundary was found");

        await using (var current = connection.CreateCommand())
        {
            current.CommandText = "SELECT coalesce(compacted_version, 0) FROM mt_streams WHERE id = @id";
            current.Parameters.AddWithValue("id", worldId);
            var already = Convert.ToInt64(await current.ExecuteScalarAsync(ct) ?? 0L);
            if (already >= version)
                return (true, false, watermarkTick, 0, null);
        }

        long deleted;
        await using (var delete = connection.CreateCommand())
        {
            delete.CommandText = "DELETE FROM mt_events WHERE stream_id = @id AND version <= @version";
            delete.Parameters.AddWithValue("id", worldId);
            delete.Parameters.AddWithValue("version", version);
            deleted = await delete.ExecuteNonQueryAsync(ct);
        }

        await using (var watermark = connection.CreateCommand())
        {
            watermark.CommandText =
                "UPDATE mt_streams SET compacted_version = @version WHERE id = @id AND coalesce(compacted_version, 0) < @version";
            watermark.Parameters.AddWithValue("id", worldId);
            watermark.Parameters.AddWithValue("version", version);
            await watermark.ExecuteNonQueryAsync(ct);
        }

        return (true, false, watermarkTick, deleted, null);
    }

    private static async Task<long> DeleteUpToAsync(
        NpgsqlConnection connection,
        IReadOnlyList<(Guid StreamId, long Version)> streams,
        CancellationToken ct)
    {
        var ids = streams.Select(s => s.StreamId).ToArray();
        var versions = streams.Select(s => s.Version).ToArray();

        long deleted;
        await using (var delete = connection.CreateCommand())
        {
            delete.CommandText =
                """
                DELETE FROM mt_events e
                USING unnest(@ids::uuid[], @versions::bigint[]) AS t(id, version)
                WHERE e.stream_id = t.id AND e.version <= t.version
                """;
            delete.Parameters.AddWithValue("ids", ids);
            delete.Parameters.AddWithValue("versions", versions);
            deleted = await delete.ExecuteNonQueryAsync(ct);
        }

        await using (var watermark = connection.CreateCommand())
        {
            watermark.CommandText =
                """
                UPDATE mt_streams s SET compacted_version = t.version
                FROM unnest(@ids::uuid[], @versions::bigint[]) AS t(id, version)
                WHERE s.id = t.id AND coalesce(s.compacted_version, 0) < t.version
                """;
            watermark.Parameters.AddWithValue("ids", ids);
            watermark.Parameters.AddWithValue("versions", versions);
            await watermark.ExecuteNonQueryAsync(ct);
        }

        return deleted;
    }

    /// <summary>
    /// Reads one family's documents. A family whose table Marten has not created yet (a document type
    /// registered only by its first write, e.g. <c>PlayerDocument</c>) has no aggregate to compact, not a
    /// failure to compact: Postgres' <c>undefined_table</c> maps to an empty family, so a fresh world's first
    /// pass does not fail on a table its first player has not caused to exist.
    /// </summary>
    private async Task<List<T>> QueryAsync<T>(CancellationToken ct) where T : class
    {
        try
        {
            await using var session = documentStore.LightweightSession();
            return (await session.Query<T>().ToListAsync(ct)).ToList();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            logger?.LogDebug(
                "Stream compaction found no {Document} documents (relation does not exist yet)", typeof(T).Name);
            return [];
        }
    }

    public override void Dispose()
    {
        dataSource.Dispose();
        base.Dispose();
    }
}
