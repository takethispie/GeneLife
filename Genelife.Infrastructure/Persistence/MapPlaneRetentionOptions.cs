namespace Genelife.Api.Persistence;

/// <summary>
/// Retention for the <c>map_planes</c> table (<c>docs/plans/event-sourced-world-state.md</c> §5, P4): how many
/// stored planes the table keeps. Bound from the <c>Persistence:MapPlanes</c> configuration section, and read by
/// <see cref="PostgresMapPlaneStore"/> at construction — the same shape as
/// <see cref="SnapshotRetentionOptions"/>, because it is the same problem one table over.
///
/// <para>
/// <b>The growth this prevents.</b> Every <b>world identity</b> — a spec hash, a generator version and a pass
/// manifest — writes a full plane row, and nothing ever pruned one. A plane is the whole tile plane encoded
/// (~10–20 MB of runs for a 16 000² world), so each regenerated or replaced world left that much behind that
/// nobody reads again: <see cref="PostgresMapPlaneStore.Load"/> only ever returns the rows claiming the spec hash
/// the save names, and the loader only ever decodes the one whose identity the pointer matches. The table grew by
/// one dead plane per world, for as long as the server is used, and a plane is two orders of magnitude larger
/// than a capture — so this is the table where "unbounded" costs the most per row.
/// </para>
///
/// <para>
/// <b>Why two.</b> A plane is not a journal: it is not read once per capture, it is read once per boot, and the
/// only plane a boot can use is the one the newest save points at. Keeping the newest two bounds the table at
/// <b>two planes plus, at most, the one the newest save still points at</b> — three rows, ~30–60 MB — and still
/// leaves the identity the current world replaced, which is the only other plane a surviving snapshot could name:
/// a generator version that bumped while the spec hash stayed keeps the old identity reachable, and a world
/// replacement that failed between the plane write and the snapshot write leaves the previous pointer in force.
/// Beyond that, an older plane is not rollback depth — the snapshot journal is (see
/// <see cref="SnapshotRetentionOptions.Keep"/>) — it is bytes nobody can resolve.
/// </para>
///
/// <para>
/// <b>The trade, stated rather than implied.</b> Rollback depth for terrain <i>is</i> <see cref="Keep"/>: after a
/// world is replaced, the plane of the world before it survives one more world's worth of writes and no longer.
/// The plane is regenerable from the spec and seed in the worst case (that is the P0 trade), so what is lost is
/// time, not state.
/// </para>
/// </summary>
public sealed class MapPlaneRetentionOptions
{
    public const string SectionName = "Persistence:MapPlanes";

    /// <summary>How many stored planes the table keeps when the configuration says nothing: two.</summary>
    public const int DefaultKeep = 2;

    /// <summary>
    /// The number of newest planes to keep, ordered by <c>created_at DESC</c> — the row's "as of" stamp, which a
    /// terrain edit moves forward because it rewrites the row in place. Every row beyond that bound is deleted in
    /// the same transaction as the plane write that pruned it.
    ///
    /// <para>
    /// <c>0</c> means <b>keep every plane</b> — the escape hatch for an operator who needs the old, unbounded
    /// behaviour (a forensic run, a reproduction, a world being regenerated repeatedly on purpose) and accepts the
    /// growth. It is documented here, beside the default, on purpose: it is a switch, not something to discover by
    /// reading the store's SQL. A negative value is treated as 0, because the safe direction is to delete fewer
    /// rows.
    /// </para>
    /// </summary>
    public int Keep { get; set; } = DefaultKeep;
}
