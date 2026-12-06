using System.Threading.Channels;
using Genelife.Api.Persistence;
using Genelife.Messages.Events;
using Marten;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Genelife.Api.Services;

/// <summary>
/// Persists simulation events off the tick thread. The tick loop enqueues events and
/// never waits for the event store, so database latency cannot stall the fixed-step loop.
/// The same drain fans the events out to any registered <see cref="ISimulationEventSink"/>
/// (for example the Town bell digest), so a second consumer never has to own the
/// single-reader outbound channel.
/// </summary>
public sealed class SimulationEventWriter : BackgroundService
{
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan DropReportInterval = TimeSpan.FromSeconds(5);
    private const int MaxBatchSize = 2048;

    /// <summary>
    /// Events the simulation emits every shift cycle or every tick that carry DERIVED state: the
    /// engine recomputes them, no projection or replay reads them, and they exist for in-memory
    /// surfaces only - the day ribbon observes shift events straight off the economy's queue, not
    /// from the store. They are still forwarded to the in-memory sinks below; they are simply never
    /// appended to the event store. Measured at 5,000 genoses these three were ~38,000 rows/minute,
    /// 97% of everything still written once <c>GenosNeedsChanged</c> stopped being emitted at all
    /// (t_e2564c46).
    /// </summary>
    private static readonly HashSet<Type> NotPersisted =
    [
        typeof(ShiftStarted),
        typeof(ShiftEnded),
        typeof(TickCompleted),
    ];

    private readonly SimulationEngine engine;
    private readonly IDocumentStore? documentStore;
    private readonly ISimulationEventSink? sink;
    private readonly ILogger<SimulationEventWriter>? logger;
    private readonly IDocumentWriteCoordinator writeCoordinator;
    private bool loggedStreamShape;

    public SimulationEventWriter(
        SimulationEngine engine,
        IDocumentStore? documentStore = null,
        ISimulationEventSink? sink = null,
        ILogger<SimulationEventWriter>? logger = null,
        IDocumentWriteCoordinator? writeCoordinator = null)
    {
        this.engine = engine;
        this.documentStore = documentStore;
        this.sink = sink;
        this.logger = logger;
        this.writeCoordinator = writeCoordinator ?? new DocumentWriteCoordinator();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var reader = engine.OutboundEvents;
        var batch = new List<object>(MaxBatchSize);
        var lastDropped = 0L;
        var lastDropReport = DateTime.UtcNow;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await reader.WaitToReadAsync(stoppingToken))
                    break;

                await Task.Delay(FlushInterval, stoppingToken);

                // The world-store generation this batch belongs to, read BEFORE any event leaves the
                // channel. A world reset bumps it under the document-write gate; a batch captured before
                // the bump is discarded instead of being appended to the store the reset re-created, so the
                // replaced world's facts can never land on the new world's streams. (Nothing new is emitted
                // between the bump and the world's restart, so a batch read after the reset always belongs to
                // the store as it now stands.)
                var generation = writeCoordinator.Generation;

                while (batch.Count < MaxBatchSize && reader.TryRead(out var e))
                    batch.Add(e);

                if (batch.Count > 0)
                {
                    await DispatchAsync(batch, generation, stoppingToken);
                    batch.Clear();
                }

                var now = DateTime.UtcNow;
                if (now - lastDropReport >= DropReportInterval)
                {
                    var dropped = engine.DroppedEventCount;
                    if (dropped > lastDropped)
                    {
                        logger?.LogWarning(
                            "Dropped {DroppedEvents} simulation event(s); persistence backlog exceeded capacity",
                            dropped - lastDropped);
                        lastDropped = dropped;
                    }

                    lastDropReport = now;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsStoreUnavailable(ex))
            {
                // A down or unreachable store is a bounded, dropped-with-a-warning
                // condition: the batch is discarded and the drain continues. The
                // tick loop is never blocked — it only ever TryWrites to the
                // bounded outbound channel (DropWrite).
                logger?.LogWarning(
                    "Simulation event store unavailable; dropping {Count} event(s), loop continues ({Reason})",
                    batch.Count,
                    ex.GetType().Name);
                batch.Clear();
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Failed to persist {Count} simulation event(s)", batch.Count);
                batch.Clear();
            }
        }

        await FlushRemainingAsync(reader, batch);
    }

    private async Task FlushRemainingAsync(ChannelReader<object> reader, List<object> batch)
    {
        var generation = writeCoordinator.Generation;

        while (reader.TryRead(out var e))
        {
            batch.Add(e);
            if (batch.Count < MaxBatchSize)
                continue;

            await TryDispatchAsync(batch, generation);
            batch.Clear();
        }

        if (batch.Count > 0)
            await TryDispatchAsync(batch, generation);
    }

    private async Task TryDispatchAsync(List<object> batch, long generation)
    {
        try
        {
            await DispatchAsync(batch, generation, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Failed to persist {Count} simulation event(s) during shutdown", batch.Count);
        }
    }

    /// <summary>
    /// Fans the batch out to registered sinks, then persists it. A sink failure
    /// is logged and swallowed — the digest is a read model and must never take
    /// down persistence.
    /// </summary>
    private async Task DispatchAsync(List<object> batch, long generation, CancellationToken cancellationToken)
    {
        ForwardToSinks(batch);

        if (documentStore is not null)
            await FlushAsync(batch, generation, cancellationToken);
    }

    private void ForwardToSinks(List<object> batch)
    {
        if (sink is null)
            return;

        var tick = engine.CurrentTick;
        foreach (var e in batch)
        {
            try
            {
                sink.OnEvent(e, tick);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Event sink failed for {EventType}", e.GetType().Name);
            }
        }
    }

    private async Task FlushAsync(List<object> batch, long generation, CancellationToken cancellationToken)
    {
        // Create documents in a separate transaction so inline update
        // projections can see them. Without this, a GenosCreated followed by
        // GenosNeedsChanged in the same batch updates a document that is still
        // pending in the session and silently loses the update.
        var creates = new List<object>();
        var updates = new List<object>();
        foreach (var e in batch)
        {
            if (NotPersisted.Contains(e.GetType()))
                continue;

            // P1e: the housing family's creation facts create documents too, and the facts that update those
            // documents can follow in the same tick's batch — a unit built and its condition assessed by the
            // same maintenance pass, a property created and its units marked, a meter read and its bill
            // posted. They go first for the same reason the entity-creation facts always have.
            //
            // P1f: a restriction applied and lifted by one moderator decision, and a request created and
            // answered in one drained batch, are the same shape — the document-creating fact goes first so the
            // second transaction can see the document the first committed.
            if (e is GenosCreated or CompanyCreated or PropertyCreated or HousingUnitBuilt or UtilityMeterRead
                or SocialRequestCreated or SocialRestrictionApplied)
                creates.Add(e);
            else
                updates.Add(e);
        }

        if (!loggedStreamShape && batch.Count > 0)
        {
            loggedStreamShape = true;
            var keys = batch.Select(AggregateStreams.KeyFor).Distinct().Take(12).ToArray();
            logger?.LogInformation(
                "Events are appended to aggregate streams (P1b): {StreamCount} stream(s) in this batch, e.g. {StreamKeys}",
                batch.Select(AggregateStreams.KeyFor).Distinct().Count(),
                string.Join(", ", keys));
        }

        if (creates.Count > 0)
            await AppendBatchAsync(creates, generation, cancellationToken);
        if (updates.Count > 0)
            await AppendBatchAsync(updates, generation, cancellationToken);
    }

    private Task AppendBatchAsync(List<object> batch, long generation, CancellationToken cancellationToken)
    {
        // Inline projections upsert mt_doc_genosdocument (and its NetworkId index)
        // from these appended events, so this write contends with WorldSaveService's
        // whole-map save. Both go through the same coordinator so they cannot form
        // the 40P01 lock cycle. See DocumentWriteCoordinator.
        return writeCoordinator.ExecuteAsync(async ct =>
        {
            await using var session = documentStore!.LightweightSession();

            foreach (var e in batch)
                session.Events.Append(AggregateStreams.For(e), e);

            await session.SaveChangesAsync(ct);
        }, generation, cancellationToken);
    }

    /// <summary>
    /// True when the failure is the store being unreachable (connection refused,
    /// socket error, or a timeout) rather than a data/schema fault. These are the
    /// failures a down database produces; they must drop the batch and let the
    /// drain continue, never propagate as an unhandled fault.
    /// </summary>
    private static bool IsStoreUnavailable(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is NpgsqlException or System.Net.Sockets.SocketException or TimeoutException)
                return true;
        }

        return false;
    }
}
