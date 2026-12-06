namespace Genelife.Api.Persistence;

/// <summary>
/// The one explicit action that starts a new world from an empty store (a world reset,
/// <c>docs/plans/event-sourced-world-state.md</c> §5): every document, every event and every table of the
/// world store is <b>dropped and re-provisioned</b>, so nothing of the replaced world — its documents, its
/// history, its snapshot, its terrain — can be read by the next boot or appended to by the next world.
///
/// <para>
/// <b>Why a reset and not a delete.</b> Entity network ids are stable across a restart because the documents
/// carry them, but a new world restarts at 1, and an aggregate stream key is the network id alone
/// (<c>AggregateStreams</c>). Leaving the previous world's streams in place would fold the new world's
/// facts onto the old world's entities — two worlds in one save. The stream keys stay as they are; the reset
/// side is what guarantees the store holds exactly one world.
/// </para>
///
/// <para>
/// <b>It is an operator action, never a side effect.</b> There are exactly two callers: the
/// <c>--reset-world-store</c> command (which resets and exits, so it works even when boot refuses and the API
/// is not running) and <c>SimulationManager.CreateMap</c> (the confirmed admin "create world"). A load that
/// cannot produce a component, a missing or corrupt plane, and a snapshot at another schema version all
/// <b>refuse loudly</b> and reset nothing: a failed load must never look like a successful reset.
/// </para>
/// </summary>
public interface IWorldStoreReset
{
    /// <summary>
    /// Drops and re-provisions the whole world store: Marten's document and event schema (through Marten's
    /// own clean and schema-provisioning surface) and the two tables this store owns beside it
    /// (<c>snapshots</c>, <c>map_planes</c>), each through the store that writes its DDL.
    /// </summary>
    /// <remarks>
    /// Runs under the document-write gate with the generation bumped, so a write captured before the reset
    /// is discarded rather than landing in the re-created store. Everything is dropped before anything is
    /// re-provisioned: an interruption therefore leaves an empty store, never a store holding half a world.
    /// </remarks>
    Task ResetAsync(CancellationToken ct = default);
}
