using System.Data.Common;
using Microsoft.Extensions.Logging;

namespace Genelife.Api.Persistence;

/// <summary>
/// Serialises this process's document-store write sessions and retries the two
/// transient Postgres failures that concurrent writers can provoke.
///
/// <para><b>Why serialisation — not batching, not a bare retry.</b> The whole-map
/// save (<c>SimulationManager</c>'s periodic timer, via <c>WorldSaveService</c>)
/// and the simulation event writer
/// (<see cref="Genelife.Api.Services.SimulationEventWriter"/>) are two concurrent
/// transactions that upsert overlapping rows of <c>mt_doc_genosdocument</c> and
/// its <c>NetworkId</c> index in <i>different orders</i>. Postgres detects the
/// resulting lock cycle and aborts one with <c>40P01: deadlock detected</c>.
/// Batching is already large and cannot remove an ordering conflict; a retry
/// alone only masks an intermittent fault that recurs under load. Serialising the
/// writers removes the lock cycle by construction. The bounded retry stays as
/// defence for the one case the in-process semaphore cannot cover: a
/// <i>second process</i> (a second API replica) writing the same table.</para>
///
/// <para><b>It cannot stall the tick.</b> Every caller runs off the tick thread —
/// the periodic-save task and the background event writer. Contention only makes a
/// writer wait; the fixed-step loop never acquires the gate, and it reaches the
/// store only through the bounded, non-blocking outbound channel
/// (<c>SimulationEngine.OutboundEvents</c>, <c>DropWrite</c>).</para>
///
/// <para><b>It is also where a world-store reset serialises.</b> A reset
/// (<see cref="IWorldStoreReset"/>, §5.1 of the plan) runs under this gate with a generation bump, so every
/// write in flight finishes first and every write captured before the reset is discarded instead of landing
/// in the store the reset re-created. That is what keeps a replaced world's facts off the next world's
/// streams.</para>
/// </summary>
public interface IDocumentWriteCoordinator
{
    /// <summary>
    /// The store's reset generation, bumped once per world-store reset. A writer reads it <i>before</i> it
    /// takes the events or documents it is about to write and passes it to the guarded
    /// <see cref="ExecuteAsync(Func{CancellationToken, Task}, long, CancellationToken)"/>; a reset in
    /// between discards that write, so a batch belonging to the replaced world can never land in the
    /// store the reset re-created.
    /// </summary>
    long Generation { get; }

    /// <summary>
    /// Runs <paramref name="writeOperation"/> under the process-wide document-write
    /// gate, retrying transient Postgres failures (deadlock / serialization) with
    /// bounded exponential backoff. Non-transient failures propagate unchanged.
    /// </summary>
    Task ExecuteAsync(Func<CancellationToken, Task> writeOperation, CancellationToken cancellationToken = default);

    /// <summary>
    /// As <see cref="ExecuteAsync(Func{CancellationToken, Task}, CancellationToken)"/>, but discarded when the
    /// store has been reset since <paramref name="generation"/> was read: the write describes a world the
    /// store no longer holds. The caller need not react — the skip is logged.
    /// </summary>
    Task ExecuteAsync(Func<CancellationToken, Task> writeOperation, long generation, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a world-store reset under the gate. Every write already in flight completes first, the
    /// generation is bumped (discarding every write captured before it), and the reset then runs with no
    /// other store writer able to interleave. The bump happens <i>before</i> the reset, so a reset that
    /// throws still invalidates the writes of the world it was replacing.
    /// </summary>
    Task ExecuteResetAsync(Func<CancellationToken, Task> resetOperation, CancellationToken cancellationToken = default);
}

public sealed class DocumentWriteCoordinator : IDocumentWriteCoordinator
{
    private const int MaxAttempts = 5;

    // 40P01 = deadlock_detected, 40001 = serialization_failure. Both mean "this
    // transaction was aborted, the connection is still usable, retry it".
    private static readonly string[] TransientSqlStates = { "40P01", "40001" };

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ILogger<DocumentWriteCoordinator>? logger;
    private long generation;

    public DocumentWriteCoordinator(ILogger<DocumentWriteCoordinator>? logger = null)
    {
        this.logger = logger;
    }

    public long Generation => Interlocked.Read(ref generation);

    public Task ExecuteAsync(
        Func<CancellationToken, Task> writeOperation,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(writeOperation, requiredGeneration: null, cancellationToken);

    public Task ExecuteAsync(
        Func<CancellationToken, Task> writeOperation,
        long generation,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(writeOperation, requiredGeneration: generation, cancellationToken);

    public async Task ExecuteResetAsync(
        Func<CancellationToken, Task> resetOperation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resetOperation);

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The bump comes first, and is unconditional: from here on every write captured before the
            // reset is discarded, so a reset that fails halfway still cannot be polluted by the world it
            // was replacing. Deliberately no transient retry — a DDL failure is the operator's to see.
            var resetGeneration = Interlocked.Increment(ref generation);
            logger?.LogWarning(
                "World store reset started under the document-write gate (generation {Generation}); every "
                + "write captured before it is discarded",
                resetGeneration);

            await resetOperation(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task ExecuteAsync(
        Func<CancellationToken, Task> writeOperation,
        long? requiredGeneration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writeOperation);

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (requiredGeneration is { } required && required != Generation)
            {
                // The world this write belongs to was replaced while the write waited for the gate.
                logger?.LogInformation(
                    "Discarded a document-store write captured before a world reset (generation {Required}, "
                    + "store now {Current})",
                    required,
                    Generation);
                return;
            }

            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await writeOperation(cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (attempt < MaxAttempts && IsTransient(ex))
                {
                    var delay = TimeSpan.FromMilliseconds(20 * Math.Pow(2, attempt - 1));
                    logger?.LogWarning(
                        ex,
                        "Transient document-store write failure (attempt {Attempt}/{Max}); retrying in {DelayMs:F0}ms",
                        attempt,
                        MaxAttempts,
                        delay.TotalMilliseconds);
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    internal static bool IsTransient(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbException db &&
                db.SqlState is { } state &&
                Array.IndexOf(TransientSqlStates, state) >= 0)
            {
                return true;
            }
        }

        return false;
    }
}
