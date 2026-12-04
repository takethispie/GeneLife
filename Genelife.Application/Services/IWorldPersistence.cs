using Arch.Core;
using Genelife.Components.Employment;

namespace Genelife.Api.Services;

/// <summary>
/// Marker for a consistent capture of the world document state. The concrete
/// batch is owned by the persistence implementation so the application layer
/// never sees the storage-specific document types.
/// </summary>
public interface IWorldSaveBatch
{
}

/// <summary>
/// Builds a save batch a bounded slice of entities at a time. The periodic save
/// walks the world over several ticks so no single pass holds the world lock long
/// enough to starve the tick; <see cref="AddEntities"/> is therefore called with
/// consecutive, non-overlapping slices of one entity list and the result is the
/// same batch <see cref="IWorldPersistence.Build"/> produces in one pass.
/// </summary>
public interface IWorldSaveBatchBuilder
{
    /// <summary>
    /// Adds every entity in the slice that has a document projection. The caller
    /// owns the world lock for the duration of the call.
    /// </summary>
    void AddEntities(ReadOnlySpan<Entity> entities);

    /// <summary>Seals the batch. Must be called after the last slice.</summary>
    IWorldSaveBatch Complete();
}

/// <summary>
/// Port for capturing and persisting the document projection of the live
/// simulation world. Implemented by the Marten-backed infrastructure layer.
/// </summary>
public interface IWorldPersistence
{
    IWorldSaveBatch? Build(World world, EmploymentIndex employmentIndex);

    /// <summary>
    /// Starts an incremental build. The caller feeds it entity slices and must
    /// call <see cref="IWorldSaveBatchBuilder.Complete"/> once the whole list has
    /// been added.
    /// </summary>
    IWorldSaveBatchBuilder BeginBuild(World world, EmploymentIndex employmentIndex);

    Task SaveBatchAsync(IWorldSaveBatch batch);
}
