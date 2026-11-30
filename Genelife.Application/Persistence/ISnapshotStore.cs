namespace Genelife.Api.Persistence;

public interface ISnapshotStore
{
    Task InitializeAsync(CancellationToken ct = default);
    void Save(PersistedWorldState state);
    PersistedWorldState? LoadLatest();

    /// <summary>
    /// Deletes every stored snapshot. A world reset calls this so the snapshot
    /// journal is scoped to the CURRENT world: <see cref="LoadLatest"/> resolves the
    /// highest tick, and a fresh world's clock restarts at the world epoch (0), so a
    /// surviving snapshot from the replaced world (a much higher tick) would
    /// otherwise win the next <see cref="LoadLatest"/> and resurrect that world.
    /// </summary>
    void Clear();
}