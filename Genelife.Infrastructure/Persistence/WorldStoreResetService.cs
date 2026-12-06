using Marten;
using Microsoft.Extensions.Logging;

namespace Genelife.Api.Persistence;

/// <summary>
/// The world store's reset (<see cref="IWorldStoreReset"/>, <c>docs/plans/event-sourced-world-state.md</c>
/// §5.1): every document, every event and every table of the store is dropped and re-provisioned, so the
/// store afterwards holds no trace of the world it replaced.
///
/// <para>
/// <b>Marten's schema is dropped through Marten's own surface, not a statement of ours.</b>
/// <c>IDocumentStore.Advanced.Clean.CompletelyRemoveAllAsync()</c> removes all Marten-related schema objects
/// for the configured schema — the document tables, their indexes, the event store's tables and its
/// functions — and <c>IDocumentStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync(AutoCreate.CreateOrUpdate)</c>
/// re-applies the configured model to the live database. No statement here names <c>mt_events</c>,
/// <c>mt_streams</c> or <c>mt_doc_*</c>: that is Marten's schema and it moves between versions.
/// </para>
///
/// <para>
/// <b>The two tables beside it are dropped through the stores that own their DDL.</b> <c>snapshots</c> and
/// <c>map_planes</c> are not Marten documents (nothing queries inside the plane payload), so Marten's clean
/// surface cannot see them: it removes <i>Marten-related</i> objects only. Each store drops its own table
/// with the qualified name it already derives and then re-provisions it with its own <c>InitializeAsync</c>
/// DDL — the same `CREATE TABLE IF NOT EXISTS` a boot runs — so the reset cannot drift from boot. If a
/// future phase adds another non-Marten table to this schema, it must be dropped and re-provisioned here
/// too; the plan says so.
/// </para>
///
/// <para>
/// <b>The order is every drop, then every provision.</b> A reset interrupted in the middle therefore leaves
/// an <i>empty</i> store — oldest snapshot gone, no documents, no events, possibly tables missing — and never
/// a store that holds half a world. That state is recoverable without a psql step: the next boot re-applies
/// Marten's configured schema (the API already does this eagerly at startup) and each store's
/// <c>InitializeAsync</c> recreates its table, and with no snapshot it loads nothing and generates a fresh
/// world on request.
/// </para>
/// </summary>
public sealed class WorldStoreResetService : IWorldStoreReset
{
    private readonly IDocumentStore documentStore;
    private readonly ISnapshotStore snapshotStore;
    private readonly IMapPlaneStore? mapPlaneStore;
    private readonly IDocumentWriteCoordinator writeCoordinator;
    private readonly ILogger<WorldStoreResetService>? logger;

    public WorldStoreResetService(
        IDocumentStore documentStore,
        ISnapshotStore snapshotStore,
        IMapPlaneStore? mapPlaneStore = null,
        IDocumentWriteCoordinator? writeCoordinator = null,
        ILogger<WorldStoreResetService>? logger = null)
    {
        this.documentStore = documentStore;
        this.snapshotStore = snapshotStore;
        this.mapPlaneStore = mapPlaneStore;
        this.writeCoordinator = writeCoordinator ?? new DocumentWriteCoordinator();
        this.logger = logger;
    }

    public async Task ResetAsync(CancellationToken ct = default)
    {
        var schema = documentStore.Options.DatabaseSchemaName;
        logger?.LogWarning(
            "WORLD STORE RESET (explicit operator action): dropping and re-provisioning every document, every "
            + "event and every table of the world store in schema {Schema}. The replaced world will not load again.",
            schema);

        await writeCoordinator.ExecuteResetAsync(async token =>
        {
            // ---- drop: Marten's own schema first, then the two tables beside it ----
            await documentStore.Advanced.Clean.CompletelyRemoveAllAsync(token);
            logger?.LogInformation("World store reset: Marten's document and event schema dropped");

            await snapshotStore.DropAsync(token);
            logger?.LogInformation("World store reset: the snapshot journal table dropped");

            if (mapPlaneStore is not null)
            {
                await mapPlaneStore.DropAsync(token);
                logger?.LogInformation("World store reset: the tile-plane table dropped");
            }

            // ---- provision: the configured Marten model, then each store's own DDL ----
            await documentStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync(JasperFx.AutoCreate.CreateOrUpdate);
            logger?.LogInformation(
                "World store reset: Marten's document and event schema re-provisioned from the configured model");

            await snapshotStore.InitializeAsync(token);
            logger?.LogInformation("World store reset: the snapshot journal table re-provisioned");

            if (mapPlaneStore is not null)
            {
                await mapPlaneStore.InitializeAsync(token);
                logger?.LogInformation("World store reset: the tile-plane table re-provisioned");
            }
        }, ct);

        logger?.LogWarning(
            "WORLD STORE RESET complete: the store is empty and provisioned. Nothing of the replaced world can be "
            + "loaded; a world is created by POST /api/simulation/start or POST /api/map/create (confirm: true).");
    }
}
