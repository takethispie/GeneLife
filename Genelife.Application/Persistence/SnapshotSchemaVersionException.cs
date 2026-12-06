namespace Genelife.Api.Persistence;

/// <summary>
/// A stored world save is at a snapshot schema this build does not read. There is no migration
/// ladder any more (P0, <c>docs/plans/event-sourced-world-state.md</c> §3.5 and §5): a save is read
/// at exactly one schema version, and anything else is refused rather than converted or silently
/// reset. The message names both versions and states the action, because the only correct response
/// is an operator's — delete the save and start a fresh world.
/// </summary>
public sealed class SnapshotSchemaVersionException : InvalidOperationException
{
    public SnapshotSchemaVersionException(int saveSchemaVersion)
        : base(Describe(saveSchemaVersion))
    {
        SaveSchemaVersion = saveSchemaVersion;
        CurrentSchemaVersion = PersistedWorldState.CurrentSchemaVersion;
    }

    /// <summary>The schema version the stored save was written at.</summary>
    public int SaveSchemaVersion { get; }

    /// <summary>The schema version this build reads — and the only one it reads.</summary>
    public int CurrentSchemaVersion { get; }

    private static string Describe(int saveSchemaVersion) =>
        $"The saved world is at snapshot schema {saveSchemaVersion}; this build reads snapshot schema "
        + $"{PersistedWorldState.CurrentSchemaVersion} and does not migrate saves. "
        + "Delete the save and start a fresh world.";
}
