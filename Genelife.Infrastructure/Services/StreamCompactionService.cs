using Genelife.Api.Models;
using Genelife.Api.Projections;
using Genelife.Messages.Events;
using JasperFx.Events;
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
/// <param name="RetiredEvents">
/// The number of events the pass retired: the sum, over the streams whose compaction watermark advanced, of
/// the versions it advanced through. Each of those versions is one event that is no longer in the stream —
/// deleted, except that each retired stream gains one <c>Compacted&lt;StreamRetirement&gt;</c> marker, and a
/// stream whose cutoff was short of its version keeps the events after the cutoff. It is read back from the
/// streams after the pass rather than assumed, so a stream Marten refused to fold contributes nothing.
/// </param>
/// <param name="DocumentlessStreams">
/// How many of <paramref name="CompactedStreams"/> had no document. They are counted apart because they are
/// the one retirement with no document behind it: those events are retired because nothing reads them, not
/// because a projection already holds their state.
/// </param>
/// <param name="DeferredStreams">
/// The backlog the pass left: streams with no document that still hold events, either because the per-pass
/// budget was spent or because the pass has not yet proved that nothing appends to them. A pass with a
/// backlog is a partial pass, and the number is reported so it cannot be read as a finished one.
/// </param>
public sealed record StreamCompactionReport(
    DateTimeOffset At,
    long BoundaryTick,
    long WatermarkTick,
    int CompactedStreams,
    long RetiredEvents,
    int DocumentlessStreams,
    long DocumentlessEvents,
    int DeferredStreams,
    long DeferredEvents,
    int SkippedStreams,
    string? SkipReason,
    bool Failed = false)
{
    public static StreamCompactionReport None { get; } =
        new(DateTimeOffset.MinValue, 0, 0, 0, 0, 0, 0, 0, 0, 0, "no pass has run");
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
/// <b>The mechanism is Marten's compaction API, not SQL against Marten's tables.</b> The application never
/// touches <c>mt_events</c>, <c>mt_streams</c> or <c>mt_doc_*</c>: those are implementation detail, they move
/// between Marten versions, and a statement against them bypasses the store's schema and tenant handling.
/// What the pass uses instead is the public surface Marten 9.62 exposes:
/// </para>
///
/// <list type="bullet">
///   <item><description>
///     <c>QueryStreamStates()</c> — every stream as a <c>StreamState</c>: identity, <c>Version</c> and
///     <c>CompactedVersion</c>. This is the pass's read of "what exists and how far has it been retired",
///     the question the old <c>SELECT … FROM mt_streams</c> answered.
///   </description></item>
///   <item><description>
///     <c>FetchStreamAsync(…, fromVersion: …)</c> — the <c>world</c> stream's events since its watermark, to
///     find the checkpoints the currentness rule allows the pass to retire.
///   </description></item>
///   <item><description>
///     <c>CompactStreamAsync&lt;StreamRetirement&gt;(stream, x =&gt; x.Version = cutoff)</c> — the retirement
///     itself: Marten folds the events through the cutoff into one
///     <c>Compacted&lt;StreamRetirement&gt;</c> marker, deletes the folded events, and stamps the stream's
///     compaction watermark in the same unit of work. One call per stream, no statement of ours.
///   </description></item>
/// </list>
///
/// <para>
/// <b>Why the marker and not the aggregate's state.</b> A document is already the snapshot this design
/// loads from: the loader reads documents and no stream is reconstituted. Folding a stream into its real
/// aggregate would keep a second copy of every aggregate's state beside the document it duplicates, built
/// by a second implementation of the same projection. <see cref="StreamRetirement"/> records only what the
/// documents cannot: that the events through a version are retired, because their state is in the document.
/// A stream therefore ends up as its marker plus the events appended since — and the last folded event's
/// version is what the watermark reads.
/// </para>
///
/// <para>
/// <b>Why not archival.</b> <c>ArchiveStream</c> is public and marks a stream's events retired, but it is
/// terminal: Marten refuses any later append to an archived stream (<c>MT001</c>). Every stream this pass
/// retires is a live aggregate that keeps receiving facts, and the <c>world</c> stream receives a checkpoint
/// every 600 ticks, so archiving would end the world at the next checkpoint. Archival is the right mechanism
/// for a stream that is finished, not for a log that has to stay writable.
/// </para>
///
/// <para>
/// <b>Streams with no document are retired too, and that is a decision rather than an oversight.</b> Before
/// P1b the writer derived a stream id from the CLR event type — <c>genelife:mt_stream:</c> + the type's full
/// name, hashed — so a store carries one stream per event type. Measured on the dev store: <b>54 streams,
/// 146 470 events</b>, the largest <c>rent_paid</c> at 110 251. Nothing has appended to them since P1b, their
/// derived state has been in the aggregate documents since then, and no part of the read path reads a stream —
/// the loader reads documents, so a stream with no document is history nobody can load. The PO's ruling
/// (2026-12-06, §4.0a) is to <b>retire them once</b>, and the pass does it exactly the way it retires every
/// other stream — the same watermark, the same <c>CompactStreamAsync</c> — rather than through a script that
/// would have to be deleted afterwards, because the pass must also be correct on a store where they are
/// already gone and on a fresh world where there are none.
/// </para>
///
/// <para>
/// <b>Which streams can legitimately have no document.</b> Two kinds, and both are expected: the pre-P1b
/// per-type streams above, and the stream of an aggregate whose document its own terminal fact deleted
/// (<c>genos_deleted</c>, <c>household_dissolved</c>, <c>company_deleted</c>, <c>trust_released</c> — the
/// projections delete those documents with the entity). A stream is retirable without a document only once
/// the pass can prove that nothing appends to it: a per-type stream by its identity
/// (<see cref="AggregateStreams.KeyFor"/> can never produce one of those ids again), any other by a whole
/// pass in which its version did not move. A stream with no document whose version <b>did</b> move is the one
/// thing the pass refuses, and it says so: something is writing history that no document folds.
/// </para>
///
/// <para>
/// <b>The world stream is stricter</b>, because a checkpoint is state about many aggregates at once: it is
/// retired only up to the highest checkpoint tick <b>every living genos document has folded</b>
/// (<c>min(CheckpointTick)</c> over living genoses), capped at the boundary being compacted. A living genos
/// with <c>CheckpointTick == 0</c> is exempt because it was created after the last checkpoint and therefore
/// was not in it. The cutoff is the last world checkpoint at or before that tick, so the events after it —
/// the newer checkpoints and the world facts of the month — stay in the stream.
/// </para>
///
/// <para>
/// <b>What it costs, and what one pass may cost.</b> The marker is one event row per retired stream; the
/// retired events are deleted, so the space is reclaimed the way any <c>DELETE</c> reclaims it — as dead
/// tuples, which autovacuum (or a scheduled <c>VACUUM</c>) has to collect. The pass runs no DDL and asks for no
/// partitioning: archived-event partitioning would only matter if the pass archived, and it does not. It is
/// also bounded: one pass retires at most <see cref="DocumentlessEventsPerPass"/> events of document-less
/// history and leaves the rest for the next pass (the dev store's 146 470 take three), so the one-time
/// retirement cannot become one long stall; document-backed streams need no such budget because a month is
/// what bounds them.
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

    /// <summary>Streams per compaction batch. Keeps each transaction short so appends are not blocked.</summary>
    private const int BatchSize = 200;

    /// <summary>
    /// The most events one pass retires from streams that have no document. Their history is the only part of
    /// the log that a month does not size — the pre-P1b per-type streams alone are 146 470 events on the dev
    /// store, 110 251 of them in a single stream — so an unbounded pass would fold all of it in one stall. At
    /// 50 000 events that store is retired over three passes and its largest stream over three rather than
    /// one; whatever a pass leaves is reported as the backlog.
    /// </summary>
    private const long DocumentlessEventsPerPass = 50_000;

    /// <summary>
    /// The stream ids the writer used before P1b, when a stream was one per event type rather than one per
    /// aggregate: SHA-256 of <c>"genelife:mt_stream:" + typeof(T).FullName</c>, which is
    /// <see cref="AggregateStreams.IdFor"/> of the type's full name — the same function applied to a key no
    /// route produces today. Measured on the dev store: 54 such streams, 146 470 events.
    ///
    /// <para>
    /// Identity is what makes them retirable on sight: <see cref="AggregateStreams.KeyFor"/> maps every
    /// persisted event to an aggregate key (<c>genos-…</c>, <c>household-…</c>, <c>unit-…</c>,
    /// <c>company-…</c>, <c>trust-…</c>, <c>player-…</c>, <c>family-invitation-…</c>, <c>world</c>), and no
    /// aggregate key is a CLR type name, so nothing in the codebase can append to one of these ids again.
    /// </para>
    /// </summary>
    private static readonly HashSet<Guid> LegacyPerTypeStreamIds = EventTypes()
        .Select(type => AggregateStreams.IdFor(type.FullName!))
        .ToHashSet();

    /// <summary>
    /// Every event type the messages assembly declares — the candidates a pre-P1b per-type stream can exist
    /// for. A type removed from the assembly since then is not in this set, so its stream is not recognised
    /// on sight; it is retired by the slower proof instead (a pass in which nothing appends to it).
    /// </summary>
    private static IEnumerable<Type> EventTypes() =>
        typeof(WorldCheckpoint).Assembly.GetTypes().Where(type =>
            type.Namespace == "Genelife.Messages.Events" &&
            type is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false });

    /// <summary>
    /// Grace after the boundary before a pass starts: two checkpoint intervals (1 200 ticks = 60 real
    /// seconds at 20 ticks/s), which is longer than the periodic save's 30 s cadence, so the month's save
    /// has run. The checkpoint at the boundary itself is a multiple of 600 and is already folded.
    /// </summary>
    private static readonly long BoundaryGraceTicks = 2 * SimulationCheckpoint.IntervalTicks;

    private readonly SimulationEngine engine;
    private readonly IDocumentStore documentStore;
    private readonly StreamCompactionHealth health;
    private readonly ILogger<StreamCompactionService>? logger;

    /// <summary>-1 means "not resolved from the store yet"; 0 means "never compacted".</summary>
    private long lastCompactedBoundary = -1;

    /// <summary>
    /// The version each stream with no document had at the previous pass. A stream is retirable without a
    /// document only when a whole pass has gone by without its version moving, i.e. only when nothing appends
    /// to it; the map is rebuilt every pass, so a stream that disappears drops out of it. Empty at start, so
    /// the first pass after a restart proves the streams it has not seen rather than retiring them.
    /// </summary>
    private readonly Dictionary<Guid, long> documentlessVersions = new();

    private bool overdueWarned;
    private bool storeWarningLogged;

    public StreamCompactionService(
        SimulationEngine engine,
        IDocumentStore documentStore,
        StreamCompactionHealth health,
        ILogger<StreamCompactionService>? logger = null)
    {
        this.engine = engine;
        this.documentStore = documentStore;
        this.health = health;
        this.logger = logger;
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
                "Stream compaction at the in-game month boundary tick {Boundary} skipped {Skipped} stream(s) it " +
                "cannot retire ({Reason}). Their events stay in the log; the world stays loadable.",
                report.BoundaryTick, report.SkippedStreams, report.SkipReason ?? "no reason recorded");
        }

        logger?.LogInformation(
            "Stream compaction (P3) at the in-game month boundary tick {Boundary}: retired {Streams} stream(s), " +
            "{Events} event(s), of which {Documentless} had no document ({DocumentlessEvents} event(s)). World " +
            "watermark tick {Watermark}. Deferred to a later pass: {Deferred} stream(s), {DeferredEvents} " +
            "event(s). Refused/skipped: {Skipped} stream(s){Reason}.",
            report.BoundaryTick, report.CompactedStreams, report.RetiredEvents,
            report.DocumentlessStreams, report.DocumentlessEvents, report.WatermarkTick,
            report.DeferredStreams, report.DeferredEvents,
            report.SkippedStreams, report.SkipReason is null ? string.Empty : " (" + report.SkipReason + ")");
    }

    /// <summary>
    /// The boundary of the last pass, recovered from the store so a restart does not lose it: the oldest
    /// checkpoint still in the <c>world</c> stream is the first one after a compaction retired the rest, so
    /// one checkpoint interval before it is the boundary that was compacted, floored to a month. No
    /// watermark, or no checkpoint left in the stream, means nothing has been compacted.
    ///
    /// <para>
    /// Both facts come from the public surface: the watermark is <c>StreamState.CompactedVersion</c>, and the
    /// checkpoints are the stream's own events read from the version after it. Nothing here reads
    /// <c>mt_events</c>.
    /// </para>
    /// </summary>
    private async Task<long> ResolveLastCompactedBoundaryAsync(long month, CancellationToken ct)
    {
        await using var session = documentStore.LightweightSession();

        var worldId = AggregateStreams.IdFor(AggregateStreams.WorldKey);
        var world = await session.Events.FetchStreamStateAsync(worldId, ct);
        if (world is null || world.CompactedVersion <= 0)
            return 0;

        var firstTick = FirstCheckpointTick(await WorldTailAsync(session, world, ct));
        if (firstTick is null || firstTick.Value <= SimulationCheckpoint.IntervalTicks)
            return 0;

        var lastRetired = firstTick.Value - SimulationCheckpoint.IntervalTicks;
        return (lastRetired / month) * month;
    }

    private async Task<StreamCompactionReport> CompactAsync(long boundary, CancellationToken ct)
    {
        var at = DateTimeOffset.UtcNow;
        var worldId = AggregateStreams.IdFor(AggregateStreams.WorldKey);

        // 1. The documents are the authority for every stream that has one: a documented stream is compacted
        //    because its document is the snapshot, so "the document must exist" is structural, not a check
        //    that can be forgotten. The genoses are kept too: the world stream's currentness test is read off
        //    them. A stream with no document is not in this map and is handled on its own proof in step 3.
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

        await using var session = documentStore.LightweightSession();

        // 2. The streams and their watermarks, from the store's own stream-state query. This is the pass's
        //    whole read of the streams table, and it is the public shape of it: identity, version and
        //    CompactedVersion per stream.
        var before = await StreamStatesAsync(session, ct);
        var world = before.FirstOrDefault(state => state.Id == worldId);
        var worldTail = await WorldTailAsync(session, world, ct);

        // 3. Per-aggregate streams: the document is the snapshot, so its whole committed history is covered.
        //    Streams with no document are collected apart: they are retired by the same call, but only once the
        //    pass can prove nothing appends to them (the class comment says which they are and why).
        var pending = new List<(Guid StreamId, long Version)>();
        var documentless = new List<StreamState>();
        var stillWriting = new List<StreamState>();
        var firstSighting = new List<StreamState>();

        foreach (var state in before)
        {
            if (state.Id == worldId)
                continue;

            // An archived stream is already retired: Marten refuses appends to it and hides its events from
            // every read, so there is nothing left for a pass to fold.
            if (state.IsArchived)
                continue;

            if (streams.ContainsKey(state.Id))
            {
                if (state.Version > state.CompactedVersion)
                    pending.Add((state.Id, state.Version));
                continue;
            }

            if (state.Version <= state.CompactedVersion)
                continue;

            // What it still holds is Version minus CompactedVersion, read from the store rather than estimated:
            // the watermark is what an earlier pass retired, if any.
            if (LegacyPerTypeStreamIds.Contains(state.Id))
            {
                // A pre-P1b per-type stream: no route produces this id any more, so nothing can append to it.
                documentless.Add(state);
                continue;
            }

            if (!documentlessVersions.TryGetValue(state.Id, out var versionLastPass))
                firstSighting.Add(state);           // prove it over the next pass before touching it
            else if (versionLastPass == state.Version)
                documentless.Add(state);            // a whole pass with no append: nothing writes here
            else
                stillWriting.Add(state);            // something appends to a stream no document folds
        }

        // 4. The world stream: only up to the checkpoint every living genos document has folded.
        var worldPass = DecideWorldPass(boundary, genoses, world, worldTail);

        // 5. The retirement itself, through Marten: one call per stream folds the covered events into a
        //    Compacted<StreamRetirement>, deletes them and stamps the compaction watermark. Batched so each
        //    transaction stays short.
        foreach (var chunk in pending.Chunk(BatchSize))
        {
            foreach (var (streamId, version) in chunk)
                await session.Events.CompactStreamAsync<StreamRetirement>(streamId, request => request.Version = version);

            await session.SaveChangesAsync(ct);
        }

        // 6. The streams with no document, inside a per-pass budget. The budget is what keeps the one-time
        //    retirement of a store's pre-P1b history from becoming a single stall: a stream's cutoff may be
        //    short of its version, and the next pass continues from the watermark this one stamped.
        var documentlessWork = new List<(Guid StreamId, long Cutoff)>();
        var deferredStreams = firstSighting.Count;
        long deferredEvents = 0;
        foreach (var state in firstSighting)
            deferredEvents += state.Version - state.CompactedVersion;

        var budget = DocumentlessEventsPerPass;
        foreach (var state in documentless.OrderBy(state => state.Id))
        {
            var remaining = state.Version - state.CompactedVersion;
            var take = Math.Min(remaining, budget);
            if (take <= 0)
            {
                deferredStreams++;
                deferredEvents += remaining;
                continue;
            }

            budget -= take;
            documentlessWork.Add((state.Id, state.CompactedVersion + take));

            if (take < remaining)
            {
                deferredStreams++;
                deferredEvents += remaining - take;
            }
        }

        foreach (var chunk in documentlessWork.Chunk(BatchSize))
        {
            foreach (var (streamId, cutoff) in chunk)
                await session.Events.CompactStreamAsync<StreamRetirement>(streamId, request => request.Version = cutoff);

            await session.SaveChangesAsync(ct);
        }

        // 7. The world stream, whose cutoff is the checkpoint the living genoses prove rather than its version.
        if (worldPass.Compact)
        {
            await session.Events.CompactStreamAsync<StreamRetirement>(
                worldId, request => request.Version = worldPass.CutoffVersion);
            await session.SaveChangesAsync(ct);
        }

        // 8. What the pass actually did, read back rather than assumed: the watermarks it advanced are the
        //    measured fact, so a stream Marten refused to fold is not counted as retired.
        var after = await StreamStatesAsync(session, ct);
        var watermarkAfter = new Dictionary<Guid, long>();
        foreach (var state in after)
            watermarkAfter[state.Id] = state.CompactedVersion;

        var compacted = 0;
        long retired = 0;
        var documentlessCompacted = 0;
        long documentlessRetired = 0;

        foreach (var state in before)
        {
            if (!watermarkAfter.TryGetValue(state.Id, out var watermark))
                continue;

            if (watermark <= state.CompactedVersion)
                continue;

            var advanced = watermark - state.CompactedVersion;
            compacted++;
            retired += advanced;

            if (state.Id != worldId && !streams.ContainsKey(state.Id))
            {
                documentlessCompacted++;
                documentlessRetired += advanced;
            }
        }

        // 9. What the next pass compares against: a stream with no document is retirable only when a whole pass
        //    goes by without its version moving. Rebuilt every pass, so a stream that is gone drops out of it.
        documentlessVersions.Clear();
        foreach (var state in before)
        {
            if (state.Id == worldId || state.IsArchived || streams.ContainsKey(state.Id))
                continue;

            documentlessVersions[state.Id] = state.Version;
        }

        var skipped = stillWriting.Count + (worldPass.Skipped ? 1 : 0);
        var reasons = new List<string>();
        if (stillWriting.Count > 0)
        {
            long stillWritingEvents = 0;
            foreach (var state in stillWriting)
                stillWritingEvents += state.Version - state.CompactedVersion;

            reasons.Add(
                $"{stillWriting.Count} stream(s) with no document still receiving events ({stillWritingEvents} event(s) kept)");
        }

        if (worldPass.Skipped && worldPass.Reason is not null)
            reasons.Add(worldPass.Reason);

        return new StreamCompactionReport(
            at,
            boundary,
            worldPass.WatermarkTick,
            compacted,
            retired,
            documentlessCompacted,
            documentlessRetired,
            deferredStreams,
            deferredEvents,
            skipped,
            reasons.Count == 0 ? null : string.Join("; ", reasons));
    }

    /// <summary>What the pass decided about the <c>world</c> stream, and why.</summary>
    private sealed record WorldPass(bool Compact, bool Skipped, long WatermarkTick, long CutoffVersion, string? Reason);

    /// <summary>
    /// The currentness test, stated as arithmetic: a checkpoint at tick C carries the volatile state of
    /// every genos alive at C. It is safe to retire up to C only when every living genos document has
    /// folded a checkpoint at or after C. A living genos with <c>CheckpointTick == 0</c> has folded none, so
    /// it was created after the last checkpoint and was not in C — that is the one exemption.
    /// </summary>
    private static WorldPass DecideWorldPass(
        long boundary,
        IReadOnlyList<GenosDocument> genoses,
        StreamState? world,
        IReadOnlyList<IEvent> worldTail)
    {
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
            return new WorldPass(false, true, 0, 0, "the world has no living genos document to prove the checkpoint is durable");

        if (minFoldedCheckpoint == long.MaxValue)
            return new WorldPass(false, true, 0, 0, "no living genos document has folded a checkpoint");

        var watermarkTick = Math.Min(boundary, minFoldedCheckpoint);

        if (world is null)
            return new WorldPass(false, true, watermarkTick, 0, "the world stream does not exist yet");

        // The cutoff is the version of the last checkpoint at or before the watermark: the events after it —
        // newer checkpoints and the month's world facts — are not covered by the proof, so they stay.
        var cutoff = LastCheckpointVersionAtOrBefore(worldTail, watermarkTick);
        if (cutoff is null)
            return new WorldPass(false, true, watermarkTick, 0, "no world checkpoint at or before the boundary is left to retire");

        if (cutoff.Value <= world.CompactedVersion)
            return new WorldPass(false, false, watermarkTick, 0, null);

        return new WorldPass(true, false, watermarkTick, cutoff.Value, null);
    }

    /// <summary>
    /// The streams as the store reports them. <c>QueryStreamStates</c> is Marten's composable view of the
    /// streams table, and the async terminator is the shared one from JasperFx rather than Marten's own
    /// <c>QueryableExtensions</c> (the two names collide, so the call is written out).
    /// </summary>
    private static async Task<IReadOnlyList<StreamState>> StreamStatesAsync(
        IDocumentSession session,
        CancellationToken ct)
    {
        var states = ((IReadOnlyEventStore)session.Events).QueryStreamStates();
        return await JasperFx.Events.Documents.DocumentQueryableExtensions.ToListAsync(states, ct);
    }

    /// <summary>
    /// The <c>world</c> stream's events after its compaction watermark — the only part a pass can still
    /// retire, and where the checkpoints it has to read live.
    /// </summary>
    private static async Task<IReadOnlyList<IEvent>> WorldTailAsync(
        IDocumentSession session,
        StreamState? world,
        CancellationToken ct)
    {
        var worldId = AggregateStreams.IdFor(AggregateStreams.WorldKey);
        return await session.Events.FetchStreamAsync(
            worldId,
            version: 0,
            timestamp: null,
            fromVersion: (world?.CompactedVersion ?? 0) + 1,
            token: ct);
    }

    /// <summary>The tick of the oldest checkpoint left in the stream, or null when none is.</summary>
    private static long? FirstCheckpointTick(IReadOnlyList<IEvent> events)
    {
        foreach (var @event in events)
            if (@event.Data is WorldCheckpoint checkpoint)
                return checkpoint.Tick;

        return null;
    }

    /// <summary>
    /// The version of the last checkpoint at or before <paramref name="tick"/>, or null when the stream
    /// holds none. A checkpoint is written in batches, so several events share a tick; the last of them is
    /// the one the cutoff has to be, because a partial batch would leave a checkpoint half retired.
    /// </summary>
    private static long? LastCheckpointVersionAtOrBefore(IReadOnlyList<IEvent> events, long tick)
    {
        long? version = null;
        foreach (var @event in events)
        {
            if (@event.Data is not WorldCheckpoint checkpoint || checkpoint.Tick > tick)
                continue;

            if (version is null || @event.Version > version)
                version = @event.Version;
        }

        return version;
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
}
