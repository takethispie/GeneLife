namespace Genelife.Api.Persistence;

/// <summary>
/// A stored world save is at a snapshot schema this build does not read. There is no migration
/// ladder any more (P0, <c>docs/plans/event-sourced-world-state.md</c> §3.5 and §5): a save is read
/// at exactly one schema version, and anything else is refused rather than converted or silently
/// reset. The message names both versions and states the action, because the only correct response
/// is an operator's — the world-store reset (§5.1), which is never reached from this path.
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
        + $"{PersistedWorldState.CurrentSchemaVersion} and does not migrate saves. The load is refused and "
        + "nothing was reset. To start a new world from an empty store, run the world-store reset — "
        + "`dotnet run --project Genelife.API -- --reset-world-store` drops and re-provisions every document, "
        + "every event and every table of this store — or, with the API running, POST /api/map/create with "
        + "{ \"confirm\": true }.";
}
