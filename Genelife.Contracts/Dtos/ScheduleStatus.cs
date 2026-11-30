namespace Genelife.Api.DTOs;

/// <summary>
/// The day ribbon's three — and ONLY three — block states (GDD ch.07 §7.4 item 4; ch.08 §8.5(4)):
/// <c>committed</c>, <c>scheduled</c>, <c>recorded</c>. There is deliberately no
/// "probable"/"expected"/"predicted" state: the simulation has no plan entity and must not grow a
/// predictive one. A fourth state is a defect, not an extension point.
/// </summary>
public static class ScheduleStates
{
    /// <summary>Already under way — the genoses' current action: started, will run to completion.</summary>
    public const string Committed = "committed";

    /// <summary>The recurring windows the systems will actually read (venue/office/school/civic open
    /// ticks, payday, rent-due). A read of the schedule grid the simulation executes — never a
    /// prediction of an outcome.</summary>
    public const string Scheduled = "scheduled";

    /// <summary>A bounded history of intervals already finished in the current day.</summary>
    public const string Recorded = "recorded";
}

/// <summary>
/// One block of the day schedule. It is a STRUCTURED coded fact — <c>(code, numeric fact, sinceTick)</c>
/// rendered against the simulation clock — never a server prose string (GDD ch.07 §7.4 item 2;
/// ch.08 §8.5(2)). The client owns the phrasing; <see cref="Code"/> is the only vocabulary here.
/// </summary>
public sealed class ScheduleBlockStatus
{
    /// <summary>One of <see cref="ScheduleStates"/> — committed / scheduled / recorded. Never a fourth.</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>The structured code the client renders (e.g. <c>action:working</c>, <c>venue:cafe</c>,
    /// <c>shift_ended</c>). Machine-readable; not a sentence.</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>The numeric fact the code names: for a committed/scheduled block its anchor tick
    /// (or, for an aggregate, its count); for a recorded block its occurrence count in the window.</summary>
    public long Fact { get; set; }

    /// <summary>The tick the condition has held since / is anchored at.</summary>
    public long SinceTick { get; set; }
}

/// <summary>
/// The day-ribbon schedule read model (GDD ch.07 §7.4 item 4; ch.08 §8.5(4)). A window over the
/// current in-game day split into the three honest lanes. It is derived from commitments the
/// simulation ALREADY makes (live actions, the clock/venue cadence, the outbound event channel) —
/// it introduces no parallel persistence, exactly as §8.5(6) rules for the digest.
///
/// <para><b>No prediction.</b> Every block is a fact the simulation holds now: an action in
/// progress (committed), a recurring window the systems read (scheduled), or an interval that has
/// already finished (recorded). The schedule never infers a future outcome.</para>
///
/// <para><b>Determinism.</b> For a given seed and tick the window and its blocks are a pure
/// function of the world state at that tick — the same seed produces the same schedule for the
/// same window.</para>
///
/// <para><b>The empty case stays reachable.</b> A world with no venues, no live actions and no
/// recorded events yields three empty lanes, and the client renders its explicit no-source state.</para>
/// </summary>
public sealed class ScheduleStatus
{
    /// <summary>The tick this read was captured at — the freshness stamp (equals <c>WorldDataStatus.Tick</c>).</summary>
    public long AsOfTick { get; set; }

    /// <summary>Window start: the first tick of the current in-game day.</summary>
    public long FromTick { get; set; }

    /// <summary>Window end (exclusive): the first tick of the next in-game day.</summary>
    public long ToTick { get; set; }

    /// <summary>The day length the window is built on (<c>SimulationClock.TicksPerDay</c>).</summary>
    public int TicksPerDay { get; set; }

    /// <summary>Actions in progress now.</summary>
    public List<ScheduleBlockStatus> Committed { get; set; } = new();

    /// <summary>Recurring windows the systems read within this day.</summary>
    public List<ScheduleBlockStatus> Scheduled { get; set; } = new();

    /// <summary>Intervals already finished within this day.</summary>
    public List<ScheduleBlockStatus> Recorded { get; set; } = new();

    /// <summary>Blocks per lane — the counts the ribbon prints, so the client recounts nothing.</summary>
    public int CommittedCount => Committed.Count;
    public int ScheduledCount => Scheduled.Count;
    public int RecordedCount => Recorded.Count;

    /// <summary>True when no lane has a block — the client's explicit no-source state.</summary>
    public bool IsEmpty => Committed.Count == 0 && Scheduled.Count == 0 && Recorded.Count == 0;
}
