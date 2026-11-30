using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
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

    /// <summary>Stable stream id per event type - see <see cref="StreamIdFor"/>.</summary>
    private static readonly ConcurrentDictionary<Type, Guid> StreamIds = new();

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

                while (batch.Count < MaxBatchSize && reader.TryRead(out var e))
                    batch.Add(e);

                if (batch.Count > 0)
                {
                    await DispatchAsync(batch, stoppingToken);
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
        while (reader.TryRead(out var e))
        {
            batch.Add(e);
            if (batch.Count < MaxBatchSize)
                continue;

            await TryDispatchAsync(batch);
            batch.Clear();
        }

        if (batch.Count > 0)
            await TryDispatchAsync(batch);
    }

    private async Task TryDispatchAsync(List<object> batch)
    {
        try
        {
            await DispatchAsync(batch, CancellationToken.None);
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
    private async Task DispatchAsync(List<object> batch, CancellationToken cancellationToken)
    {
        ForwardToSinks(batch);

        if (documentStore is not null)
            await FlushAsync(batch, cancellationToken);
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

    private async Task FlushAsync(List<object> batch, CancellationToken cancellationToken)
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

            if (e is GenosCreated or CompanyCreated)
                creates.Add(e);
            else
                updates.Add(e);
        }

        if (creates.Count > 0)
            await AppendBatchAsync(creates, cancellationToken);
        if (updates.Count > 0)
            await AppendBatchAsync(updates, cancellationToken);
    }

    private Task AppendBatchAsync(List<object> batch, CancellationToken cancellationToken)
    {
        // Inline projections upsert mt_doc_genosdocument (and its NetworkId index)
        // from these appended events, so this write contends with WorldSaveService's
        // whole-map save. Both go through the same coordinator so they cannot form
        // the 40P01 lock cycle. See DocumentWriteCoordinator.
        return writeCoordinator.ExecuteAsync(async ct =>
        {
            await using var session = documentStore!.LightweightSession();

            foreach (var e in batch)
                session.Events.Append(StreamIdFor(e), e);

            await session.SaveChangesAsync(ct);
        }, cancellationToken);
    }

    /// <summary>
    /// The stream an event is appended to. Events here are append-only telemetry for the inline
    /// projections: no stream is ever reconstituted (no <c>FetchStream</c>/<c>AggregateStream</c>
    /// call exists anywhere in the solution), so a UNIQUE stream per event bought nothing while
    /// doubling the write volume - <c>mt_streams</c> grew 1:1 with <c>mt_events</c>, which is why
    /// the 90M-event database was 12 GB of streams beside 35 GB of events (t_e2564c46). One stream
    /// per event TYPE keeps the stream table at a few dozen rows and the per-batch stream upserts
    /// at a few dozen instead of thousands, with no change to inline projection semantics. The id
    /// is derived deterministically from the CLR type, so a restart reuses the existing stream
    /// rather than starting another.
    /// </summary>
    private static Guid StreamIdFor(object @event) =>
        StreamIds.GetOrAdd(@event.GetType(), static type =>
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes("genelife:mt_stream:" + type.FullName));
            return new Guid(hash.AsSpan(0, 16));
        });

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
