namespace Genelife.Api.Services;

/// <summary>
/// One genos' day-scoped action ledger: the closed spans he has already lived through today, plus the
/// span he is living through now. It is the read model behind <c>GET /api/genos/{networkId}/day</c> —
/// the single timeline the ribbon draws.
///
/// <para><b>Closed spans only are history.</b> An entry is published to <see cref="Closed"/> when it
/// ends, so the timeline can never show an invented span ahead of the present. The open entry is
/// exposed separately (<see cref="HasOpen"/>) and is drawn only up to the current tick.</para>
///
/// <para><b>A span never stretches past its duration.</b> When the action declared a duration the
/// entry is closed at <c>startTick + durationTicks</c> even if no completion ever arrives (a stuck
/// action). When it declared none (an action the sim never announced a length for) the entry is closed
/// at the tick the action actually changed — measured, never guessed.</para>
///
/// <para><b>One day of data.</b> <see cref="Prune"/> drops spans that started before the current
/// day, so a rollover empties the ledger instead of leaving yesterday's blocks on the strip.</para>
/// </summary>
public sealed class GenosActionLedger
{
    /// <summary>A finished span: the action kind and the ticks it ran between.</summary>
    public readonly record struct ClosedAction(string ActionType, long StartTick, long EndTick);

    /// <summary>The action kind that means "doing nothing" — it never opens a span.</summary>
    public const string IdleAction = "idle";

    private readonly List<ClosedAction> closed = new();

    private string openAction = string.Empty;
    private long openStartTick;
    private long openExpectedEndTick;
    private bool openHasDuration;
    private long lastDayStart = long.MinValue;

    /// <summary>True while the genos is inside an action that has not ended yet.</summary>
    public bool HasOpen { get; private set; }

    /// <summary>The action kind of the open span (empty when <see cref="HasOpen"/> is false).</summary>
    public string OpenAction => openAction;

    /// <summary>The tick the open span began.</summary>
    public long OpenStartTick => openStartTick;

    /// <summary>
    /// The tick the open span is expected to end: <c>startTick + durationTicks</c>. It equals
    /// <see cref="OpenStartTick"/> for a duration-less action, which promises no forward span — the
    /// span is then closed when the action actually changes.
    /// </summary>
    public long OpenExpectedEndTick => openExpectedEndTick;

    /// <summary>The closed spans, oldest first. Not day-filtered — see <see cref="Prune"/>.</summary>
    public IReadOnlyList<ClosedAction> Closed => closed;

    /// <summary>Diagnostic count of closed spans currently held.</summary>
    public int ClosedCount => closed.Count;

    /// <summary>
    /// Records the genos' action as seen on one tick — the only call the tick loop needs. It performs
    /// the day rollover (<see cref="Prune"/>), force-closes a span whose duration elapsed
    /// (<see cref="Advance"/>), ends the span when the action changed, and opens a new span for a
    /// non-idle action. Idempotent for an unchanged action, so it is safe to call every tick.
    /// </summary>
    public void Observe(string actionType, long tick, int durationTicks, long dayStartTick)
    {
        if (dayStartTick != lastDayStart)
            RollTo(dayStartTick);

        // Captured before Advance: the safety net in Advance may close this span at its elapsed
        // duration, and the same action must not be re-opened for the tick it was force-closed on.
        var continuing = HasOpen && openAction == actionType;

        Advance(tick);

        if (string.IsNullOrEmpty(actionType) || actionType == IdleAction)
        {
            Close(tick);
            return;
        }

        if (continuing)
        {
            FillInOpenDuration(durationTicks);
            return;
        }

        Start(actionType, tick, durationTicks);
    }

    /// <summary>
    /// Begins a span for <paramref name="actionType"/> at <paramref name="tick"/>. An already-open span
    /// is closed at this tick first: an interrupted action ends when the next one starts.
    /// <paramref name="durationTicks"/> of 0 (or less) means the action declares no duration.
    /// </summary>
    public void Start(string actionType, long tick, int durationTicks)
    {
        ArgumentException.ThrowIfNullOrEmpty(actionType);

        Close(tick);

        var duration = Math.Max(0, durationTicks);
        openAction = actionType;
        openStartTick = tick;
        openExpectedEndTick = tick + duration;
        openHasDuration = duration > 0;
        HasOpen = true;
    }

    /// <summary>
    /// Gives an open span the expected end it opened without. The action systems that assign a length
    /// run after this observer, so the first tick a span is visible can still carry no duration (a
    /// shift gets its length from <c>WorkScheduleSystem</c>, order 330). When the duration arrives the
    /// span gains its end — anchored at its START, never at the tick it was learned — without moving.
    /// Returns true when the end was filled in.
    /// </summary>
    public bool FillInOpenDuration(int durationTicks)
    {
        if (!HasOpen || openHasDuration || durationTicks <= 0)
            return false;

        openExpectedEndTick = openStartTick + durationTicks;
        openHasDuration = true;
        return true;
    }

    /// <summary>
    /// Ends the open span at <paramref name="tick"/>, clamped to its expected end so an action cannot
    /// be stretched by a late completion. No-op when nothing is open.
    /// </summary>
    public void Close(long tick)
    {
        if (!HasOpen)
            return;

        var end = openHasDuration && openExpectedEndTick < tick ? openExpectedEndTick : tick;
        if (end < openStartTick)
            end = openStartTick;

        closed.Add(new ClosedAction(openAction, openStartTick, end));
        HasOpen = false;
        openAction = string.Empty;
    }

    /// <summary>
    /// Closes an open span whose duration has elapsed without a completion ever arriving. This is the
    /// safety net that keeps a stuck action from stretching for ever; a span that is still within its
    /// duration is left alone.
    /// </summary>
    public void Advance(long tick)
    {
        if (HasOpen && openHasDuration && tick >= openExpectedEndTick)
            Close(tick);
    }

    /// <summary>
    /// Applies a day boundary. Closed spans from the previous day are dropped, and an open span that
    /// already ENDED before the new day is dropped rather than carried into today: it is not in
    /// flight, it finished yesterday. A span still running across the boundary (its declared end is
    /// inside the new day, or it declared no duration at all) is kept — the genos really is inside it.
    /// </summary>
    public int Prune(long dayStartTick)
    {
        if (HasOpen && openHasDuration && openExpectedEndTick < dayStartTick)
            DropOpen();

        return closed.RemoveAll(entry => entry.StartTick < dayStartTick);
    }

    /// <summary>
    /// Settles a ledger the tick loop did not observe this tick: a genos who died, was despawned or
    /// otherwise left the world while an action was open. That entity is gone, so no action transition
    /// will ever close the span, and every consumer of the ledger would keep seeing an action the
    /// simulation has already ended (t_be815b97). The span is closed at <paramref name="tick"/> —
    /// clamped to a declared expected end — and the day rollover is applied, so a genos who vanished
    /// yesterday cannot stain today. Returns true when a span was closed.
    /// </summary>
    public bool Settle(long tick, long dayStartTick)
    {
        if (dayStartTick != lastDayStart)
            RollTo(dayStartTick);

        if (!HasOpen)
            return false;

        Advance(tick);
        if (HasOpen)
            Close(tick);

        return true;
    }

    private void RollTo(long dayStartTick)
    {
        lastDayStart = dayStartTick;
        Prune(dayStartTick);
    }

    /// <summary>Forgets the open span without recording it: it belongs to a day that is already gone.</summary>
    private void DropOpen()
    {
        HasOpen = false;
        openAction = string.Empty;
    }

    /// <summary>Drops everything (world reset / shutdown).</summary>
    public void Clear()
    {
        closed.Clear();
        HasOpen = false;
        openAction = string.Empty;
        openStartTick = 0;
        openExpectedEndTick = 0;
        openHasDuration = false;
        lastDayStart = long.MinValue;
    }
}
