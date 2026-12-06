namespace Genelife.Api.Persistence;

/// <summary>
/// The load path (P1b, <c>docs/plans/event-sourced-world-state.md</c> §3.2 and §3.4). At start the world
/// is not "restored from a blob": it is <b>built from the projection</b>, and this is the step that reads
/// the projection's documents and hands the engine a state it can turn into ECS entities.
///
/// <para>
/// <b>The contract.</b> A load either produces every component the world needs or it <b>refuses</b>, naming
/// the component and the entity. It never assembles an entity with a default value and says nothing: with
/// manual-only acceptance, an entity that quietly comes back with default needs is the failure nobody
/// would notice (§3.4, §6).
/// </para>
///
/// <para>
/// The implementation lives in the infrastructure layer, beside the documents it reads, and the
/// enumeration of entity type → document → components lives with it, so a component added to the world
/// has exactly one place to be declared.
/// </para>
/// </summary>
public interface IWorldLoader
{
    /// <summary>
    /// Builds the loadable state from <paramref name="snapshot"/>'s non-entity state plus the entity
    /// documents, and verifies the coverage contract. Throws <see cref="WorldLoadCoverageException"/> when
    /// a required component cannot be produced.
    /// </summary>
    Task<WorldLoadResult> LoadAsync(PersistedWorldState snapshot, CancellationToken cancellationToken = default);
}

/// <summary>
/// The state a load produced, plus the lines to log about it: which entity types came from a document,
/// which are still snapshot-sourced, and anything the load had to reconcile.
///
/// <para>
/// <b>Two halves, and only one of them is the save.</b> <see cref="State"/> is the snapshot's non-entity state and
/// is what a store wrote; <see cref="Entities"/> is the entity rows the load built from the projection's documents
/// and is never serialised (P2: the blob carries no entity collection). Keeping them apart is the phase's whole
/// point — while the loader wrote its document-built rows back into the snapshot, the save could not stop carrying
/// a copy of the world.
/// </para>
/// </summary>
public sealed record WorldLoadResult(
    PersistedWorldState State,
    LoadedEntityState Entities,
    IReadOnlyList<string> Notes)
{
    /// <summary>
    /// The state unchanged, with no entity rows — what a host with no document store loads. That host has no
    /// documents, so it has no entity state to build: the snapshot no longer holds a copy to fall back on.
    /// </summary>
    public static WorldLoadResult Unchanged(PersistedWorldState state, params string[] notes) =>
        new(state, new LoadedEntityState(), notes);
}

/// <summary>
/// A load that cannot produce a component refuses to start. It names <b>the component</b> and <b>the
/// entity</b>, and it says where the component was expected from, because "the world came back with
/// defaults" is the one failure a manual acceptance pass would never catch (§3.4).
/// </summary>
public sealed class WorldLoadCoverageException : Exception
{
    public WorldLoadCoverageException(string entityType, string entity, string component, string reason)
        : base($"World load refused: {entityType} {entity} must have {component}, and this load cannot " +
               $"produce it — {reason}. A load never assembles an entity with a default component " +
               "(docs/plans/event-sourced-world-state.md §3.4).")
    {
        EntityType = entityType;
        Entity = entity;
        Component = component;
        Reason = reason;
    }

    /// <summary>The entity type whose coverage failed, e.g. <c>genos</c>.</summary>
    public string EntityType { get; }

    /// <summary>The entity, named by network id (and name when the loader knows it).</summary>
    public string Entity { get; }

    /// <summary>The component that could not be produced.</summary>
    public string Component { get; }

    /// <summary>Why no declared source produced it.</summary>
    public string Reason { get; }
}
