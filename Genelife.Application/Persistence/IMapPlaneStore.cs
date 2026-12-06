namespace Genelife.Api.Persistence;

/// <summary>
/// The world's stored tile plane — one row per <b>world identity</b>, in the database Marten already
/// uses (P1, <c>docs/plans/event-sourced-world-state.md</c> §3.2 and §5).
///
/// <para>
/// This is a port of its own rather than a member of <see cref="ISnapshotStore"/> because the two have
/// opposite write shapes: a snapshot is appended every capture and never read while the world runs,
/// while a plane is written when the ground is created or changed and read exactly once, at boot. The
/// plane is <b>not</b> a Marten document: the payload is opaque runs and nothing queries inside it.
/// </para>
/// </summary>
public interface IMapPlaneStore
{
    /// <summary>Creates the plane table if it is absent. Idempotent.</summary>
    Task InitializeAsync(CancellationToken ct = default);

    /// <summary>
    /// Drops the plane table so <see cref="InitializeAsync"/> re-provisions it. Only the world-store reset
    /// calls this (<see cref="IWorldStoreReset"/>): the plane is the replaced world's terrain, and this
    /// table's own DDL is the only place that knows how to create it again.
    /// </summary>
    Task DropAsync(CancellationToken ct = default);

    /// <summary>
    /// Every stored plane claiming <paramref name="specHash"/>, newest first. More than one can exist
    /// when a build bumps its generator version without moving the spec hash — the spec hash is computed
    /// from the generation OPTIONS, not from the generator — so the caller resolves the world's identity
    /// against this set rather than assuming a single row.
    /// </summary>
    IReadOnlyList<MapPlaneRecord> Load(string specHash);

    /// <summary>
    /// Writes the plane for its identity, replacing the row if that identity already has one (a terrain
    /// change rewrites the plane in place; a capture never does), and prunes the table to its retention bound
    /// in the same transaction.
    ///
    /// <para>
    /// <paramref name="referencedByLatestSave"/> is the identity the newest save points at — the plane a boot
    /// would resolve right now, before this write moves the pointer — and it is <b>never</b> a prune candidate.
    /// It is a parameter rather than something the store discovers because only the caller holds the pointer:
    /// the plane row carries no reference count, and the snapshot that names it is written by another store.
    /// Pass null when no save points at a plane yet. A store that is handed the wrong identity deletes fewer
    /// rows, never more — the safe direction for a pruner.
    /// </para>
    /// </summary>
    void Save(MapPlaneRecord plane, MapPlaneIdentity? referencedByLatestSave);
}
