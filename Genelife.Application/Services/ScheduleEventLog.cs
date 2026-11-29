using Genelife.Messages.Events;

namespace Genelife.Api.Services;

/// <summary>
/// A bounded, in-memory tap on the simulation's OWN event stream, for the day ribbon's RECORDED lane
/// (GDD ch.08 §8.5(4)). Like the Town bell digest (§8.5(6)) it introduces <b>no new persistence and no
/// schema change</b>: the buffer is process memory and is rebuilt from the event channel after a
/// restart. It observes the same outbound events the persistence writer drains — it is not a second
/// producer of simulation facts, only a short history of them.
///
/// <para>Only events that describe a finished interval of the day are classified (shifts, rent,
/// utilities, pensions, benefits). The ambient per-tick noise is ignored, so the buffer stays small
/// and the recorded lane reads as "what has happened today", not "every event".</para>
/// </summary>
public sealed class ScheduleEventLog
{
    /// <summary>One recorded fact: the structured code and the tick it landed on.</summary>
    public readonly record struct Entry(long Tick, string Code);

    private readonly object gate = new();
    private readonly LinkedList<Entry> buffer = new();
    private readonly int capacity;

    public ScheduleEventLog(int capacity = 8192) => this.capacity = Math.Max(1, capacity);

    /// <summary>Number of facts currently buffered (operator/diagnostic only).</summary>
    public int Count
    {
        get { lock (gate) return buffer.Count; }
    }

    /// <summary>Drops the history (world reset / shutdown). The buffer is transient, never persisted.</summary>
    public void Clear()
    {
        lock (gate) buffer.Clear();
    }

    /// <summary>
    /// Classifies one outbound simulation event and records it when it is a day-ribbon fact. Cheap by
    /// design: a type switch, and a lock only on a match — the ambient stream is dominated by other
    /// event kinds that fall straight through.
    /// </summary>
    public void Observe(object @event, long tick)
    {
        var code = CodeOf(@event);
        if (code is null)
            return;

        lock (gate)
        {
            buffer.AddLast(new Entry(tick, code));
            while (buffer.Count > capacity && buffer.First is { } oldest)
                buffer.RemoveFirst();
        }
    }

    /// <summary>
    /// The recorded facts whose tick lies in <c>[fromTick, toTick]</c>, in the order they landed
    /// (append order is deterministic for a given seed). The caller groups them into lane blocks.
    /// </summary>
    public List<Entry> Between(long fromTick, long toTick)
    {
        var result = new List<Entry>();
        lock (gate)
        {
            foreach (var entry in buffer)
                if (entry.Tick >= fromTick && entry.Tick <= toTick)
                    result.Add(entry);
        }
        return result;
    }

    /// <summary>
    /// The closed classification of events the recorded lane carries. A code is a machine token; the
    /// client owns the sentence (GDD ch.07 §7.4 item 2). Returns null for anything not part of the day.
    /// </summary>
    private static string? CodeOf(object @event) => @event switch
    {
        ShiftStarted => "shift_started",
        ShiftEnded => "shift_ended",
        ShiftInterrupted => "shift_interrupted",
        RentPaid => "rent_paid",
        RentMissed => "rent_missed",
        UtilityBillPaid => "utility_paid",
        LateFeeApplied => "late_fee",
        PensionPaid => "pension_paid",
        BenefitPaid => "benefit_paid",
        _ => null,
    };
}
