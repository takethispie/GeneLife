namespace Genelife.Api.Persistence;

/// <summary>
/// Retention for the <c>snapshots</c> table (<c>docs/plans/event-sourced-world-state.md</c> §4, P4's
/// "Postgres maintenance"): how many captures the journal keeps. Bound from the
/// <c>Persistence:Snapshots</c> configuration section, and read by
/// <see cref="PostgresSnapshotStore"/> at construction.
///
/// <para>
/// <b>Why five.</b> A save writes one row every 600 ticks — ~30 s at 20 ticks/s — and nothing pruned them,
/// so the table grew without bound: at P2's estimated ~0.15 MB per capture that is ~18 MB/hour and
/// ~430 MB/day, for as long as the world lives. Keeping the newest five bounds the table at
/// <b>5 × payload</b> — ~0.75 MB — no matter how long the world runs, and leaves four older captures
/// beside the newest one, which is enough to step back through when a capture is refused (a generator or
/// schema bump names the version it cannot load) without keeping a day of history nobody reads.
/// </para>
///
/// <para>
/// <b>The trade, stated rather than implied.</b> Rollback depth <i>is</i>
/// <see cref="Keep"/>: five captures is ~2.5 minutes of real time at the 600-tick cadence, so a world can
/// be rewound by that much and no further. The event log and the documents — not the snapshot journal —
/// are what hold the world's history; a load reads the newest loadable snapshot and replays from there.
/// </para>
/// </summary>
public sealed class SnapshotRetentionOptions
{
    public const string SectionName = "Persistence:Snapshots";

    /// <summary>How many captures the journal keeps when the configuration says nothing: five.</summary>
    public const int DefaultKeep = 5;

    /// <summary>
    /// The number of newest snapshots to keep, ordered by <c>tick DESC</c>; every row beyond that position
    /// is deleted in the same transaction as the insert that saved it.
    ///
    /// <para>
    /// <c>0</c> means <b>keep every snapshot</b> — the escape hatch for an operator who needs the old,
    /// unbounded behaviour (a forensic run, a reproduction) and accepts the growth. It is documented here,
    /// beside the default, on purpose: it is a switch, not something to discover by reading the store's
    /// SQL. A negative value is treated as 0, because the safe direction is to delete fewer rows.
    /// </para>
    /// </summary>
    public int Keep { get; set; } = DefaultKeep;
}
