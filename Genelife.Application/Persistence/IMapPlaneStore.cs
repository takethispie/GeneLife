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
    /// Every stored plane claiming <paramref name="specHash"/>, newest first. More than one can exist
    /// when a build bumps its generator version without moving the spec hash — the spec hash is computed
    /// from the generation OPTIONS, not from the generator — so the caller resolves the world's identity
    /// against this set rather than assuming a single row.
    /// </summary>
    IReadOnlyList<MapPlaneRecord> Load(string specHash);

    /// <summary>
    /// Writes the plane for its identity, replacing the row if that identity already has one (a terrain
    /// change rewrites the plane in place; a capture never does).
    /// </summary>
    void Save(MapPlaneRecord plane);
}
