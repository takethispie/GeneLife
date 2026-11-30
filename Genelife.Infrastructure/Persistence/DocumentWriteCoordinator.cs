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
/// </summary>
public interface IDocumentWriteCoordinator
{
    /// <summary>
    /// Runs <paramref name="writeOperation"/> under the process-wide document-write
    /// gate, retrying transient Postgres failures (deadlock / serialization) with
    /// bounded exponential backoff. Non-transient failures propagate unchanged.
    /// </summary>
    Task ExecuteAsync(Func<CancellationToken, Task> writeOperation, CancellationToken cancellationToken = default);
}

public sealed class DocumentWriteCoordinator : IDocumentWriteCoordinator
{
    private const int MaxAttempts = 5;

    // 40P01 = deadlock_detected, 40001 = serialization_failure. Both mean "this
    // transaction was aborted, the connection is still usable, retry it".
    private static readonly string[] TransientSqlStates = { "40P01", "40001" };

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ILogger<DocumentWriteCoordinator>? logger;

    public DocumentWriteCoordinator(ILogger<DocumentWriteCoordinator>? logger = null)
    {
        this.logger = logger;
    }

    public async Task ExecuteAsync(
        Func<CancellationToken, Task> writeOperation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writeOperation);

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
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
