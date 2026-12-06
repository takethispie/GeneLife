using System.Collections.Concurrent;

namespace Genelife.Social;

/// <summary>
/// The seam a player-keyed decision emits its fact through (P1f,
/// <c>docs/plans/event-sourced-world-state.md</c> §5).
///
/// <para>
/// <b>Why a queue and not a direct append.</b> Every social decision is made on an HTTP request thread —
/// an accepted friend request, a privacy change, a moderator's mute — while the event store is written by
/// the tick loop alone, off <c>SimulationEngine.OutboundEvents</c>, a channel declared single-writer. This
/// sink is the same shape the tick loop's other out-of-band inputs already have (<c>adminCommands</c>,
/// <c>queuedCommands</c>): the decision enqueues, <b>the tick drains</b>, and exactly one thread ever writes
/// the channel.
/// </para>
///
/// <para>
/// <b>What it costs, stated.</b> A social fact reaches the store within one tick (≤50 ms at 20 Hz) rather than
/// inside the request that made it, and a fact made while no world is running is dropped when it never gets
/// drained. Both are visible: <see cref="DroppedCount"/> counts the queue overflow and the engine logs it, and
/// a stopped world is a world whose social graph nobody is mutating to begin with.
/// </para>
///
/// <para>
/// <b>Tick.</b> <see cref="Tick"/> is set by the engine to its current tick, so a fact emitted by a method that
/// takes no tick of its own (an unfriend, an unblock, a lift) still carries the tick it happened at.
/// </para>
/// </summary>
public sealed class SocialFactSink
{
    /// <summary>Facts held for the next drain before the oldest is dropped. Far above a world's social traffic.</summary>
    public const int Capacity = 4_096;

    private readonly ConcurrentQueue<object> queue = new();
    private int pending;
    private int dropped;

    /// <summary>The simulation tick a fact emitted outside the tick loop is stamped with. Set by the engine.</summary>
    public Func<long> Tick { get; set; } = static () => 0;

    /// <summary>The tick right now, for a decision point that was given none.</summary>
    public long Now => Tick();

    /// <summary>Facts dropped because the queue was full. Logged by the engine when it drains.</summary>
    public int DroppedCount => Volatile.Read(ref dropped);

    /// <summary>Enqueues a fact for the next tick. Safe from any thread.</summary>
    public void Emit(object fact)
    {
        if (Volatile.Read(ref pending) >= Capacity)
        {
            Interlocked.Increment(ref dropped);
            return;
        }

        queue.Enqueue(fact);
        Interlocked.Increment(ref pending);
    }

    /// <summary>
    /// Moves everything queued onto <paramref name="into"/> and returns how many facts were taken. Called by the
    /// tick thread only, which is what makes the single-writer channel contract hold.
    /// </summary>
    public int Drain(List<object> into)
    {
        ArgumentNullException.ThrowIfNull(into);

        var count = 0;
        while (queue.TryDequeue(out var fact))
        {
            into.Add(fact);
            Interlocked.Decrement(ref pending);
            count++;
        }

        return count;
    }
}
