namespace Genelife.Messages.Events;

/// <summary>
/// The 600-tick checkpoint (P1b, <c>docs/plans/event-sourced-world-state.md</c> §1, §3.1): the values
/// that are recomputed every tick and therefore cannot be event-sourced one change at a time, written as
/// <b>state</b> every 600 ticks instead of as a change log every tick.
///
/// <para>
/// <b>Why not per-tick events.</b> Needs decay alone was ~1 500 rows/second — 97 % of the whole store —
/// which is why <c>GenosNeedsChanged</c> stopped being emitted at all. At checkpoint cadence the same
/// information is written ~30× less often and lands as one record per entity per checkpoint.
/// </para>
///
/// <para>
/// <b>Batched on purpose.</b> A checkpoint carries every living genos that has the volatile components,
/// so it is split into as few events as <see cref="SimulationCheckpoint.BatchSize"/> allows: the bytes
/// are identical either way, the row count is not. <see cref="BatchIndex"/>/<see cref="BatchCount"/> say
/// where a batch sits in its checkpoint so a reader can tell a whole checkpoint from a partial one.
/// </para>
///
/// <para>
/// The event is appended to the <c>world</c> stream, not to a per-genos one: a checkpoint is a
/// world-scoped fact about many aggregates at once.
/// </para>
/// </summary>
public sealed record WorldCheckpoint(
    long Tick,
    int BatchIndex,
    int BatchCount,
    List<GenosCheckpoint> Genoses);

/// <summary>
/// One genos' volatile state at a checkpoint tick: <c>Needs</c> (hunger/energy/hygiene/bladder), the
/// current action and its remaining time, world position, tile and sub-tile position, the move state
/// (target, from, to, progress), and — added in P1c — the open shift's state (<c>WorkSchedule</c>).
/// Nothing here is derivable from a fact: these are the values the simulation recomputes every tick, and
/// the shift's <c>ShiftStarted</c>/<c>ShiftEnded</c> facts are deliberately never persisted (they are
/// ~38 000 rows a minute), so a checkpoint is the only carrier an open shift can have.
/// </summary>
public sealed record GenosCheckpoint(
    ulong NetworkId,
    float Hunger,
    float Energy,
    float Hygiene,
    float Bladder,
    string ActionType,
    float ActionTimeRemaining,
    float X,
    float Y,
    bool HasTilePosition,
    int TileX,
    int TileY,
    float SubTileX,
    float SubTileY,
    bool HasMoveTarget,
    int MoveTargetX,
    int MoveTargetY,
    int MoveFromX,
    int MoveFromY,
    int MoveToX,
    int MoveToY,
    float MoveProgress,
    bool IsMoving,
    bool IsAtWork = false,
    int ShiftTicksRemaining = 0,
    long LastShiftStartTick = 0,
    long LastShiftEndTick = 0,
    long WagePaidDay = 0);

/// <summary>
/// The checkpoint's own constants, in the messages assembly so the engine that emits it and the writer
/// that persists it agree on one number.
/// </summary>
public static class SimulationCheckpoint
{
    /// <summary>
    /// Ticks between checkpoints. 600 ticks at <c>SimulationLoop.TicksPerSecond</c> (20) is 30 real
    /// seconds — the cadence the world snapshot blob already uses, and the bound a loaded document is
    /// allowed to be behind (§3.3: volatile values load up to 600 ticks stale, by design).
    /// </summary>
    public const long IntervalTicks = 600;

    /// <summary>
    /// Genoses per checkpoint event. Chosen to match <c>SimulationEventWriter</c>'s batch size, so one
    /// checkpoint never produces more events than one flush carries: a 5 000-genos world writes 3 events,
    /// not 5 000 rows.
    /// </summary>
    public const int BatchSize = 2048;
}
