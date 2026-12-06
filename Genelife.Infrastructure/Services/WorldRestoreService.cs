using Genelife.Api.Models;
using Genelife.Api.Persistence;
using Marten;
using Microsoft.Extensions.Logging;

namespace Genelife.Api.Services;

/// <summary>
/// <b>The load path</b> (P1b, <c>docs/plans/event-sourced-world-state.md</c> §3.2 and §3.4): turns the
/// projection's documents plus the snapshot's non-entity state into the state the engine builds the ECS
/// world from, and enforces the coverage contract on the way.
///
/// <para>
/// It used to be an unwired prototype that turned <see cref="GenosDocument"/> / <see cref="CompanyDocument"/>
/// into "entity blueprints" nothing consumed. It is now the step <c>SimulationManager.StartAsync</c> calls
/// before <c>SimulationEngine.Restore</c>, and what it produces is the state restore already knows how to
/// apply — so the load path and the restore cannot drift into two different worlds.
/// </para>
///
/// <para>
/// <b>What the load does, in order</b> (§3.2's boot order, minus the plane, which
/// <c>SimulationManager</c> decodes before this runs):
/// </para>
/// <list type="number">
/// <item>read the entity documents the inline projections maintain;</item>
/// <item>verify the coverage enumeration is coherent (<see cref="WorldLoadCoverage.Validate"/>);</item>
/// <item>for every genos and company the world has, verify a declared carrier produces each required
/// component — and <b>refuse</b> naming the component and the entity when none does;</item>
/// <item>take the volatile components from a checkpointed document when the document is <b>newer</b> than
/// the snapshot (the documents are folded continuously; the blob is written every 30 s), so a load never
/// regresses values the projection already knows;</item>
/// <item>hand the state to the engine, which builds the world and rebuilds the derived indices.</item>
/// </list>
///
/// <para>
/// <b>What is deliberately not done here.</b> No entity is invented: a genos or company that exists only in
/// the documents cannot be built, because the components no document carries (wallet, savings, traits,
/// birth linkage, employment, cycle counters) are stated by no fact and by no checkpoint. That case
/// <b>refuses</b> rather than dropping the entity or defaulting those components, and the message says
/// exactly which component is missing and why.
/// </para>
/// </summary>
public sealed class WorldRestoreService : IWorldLoader
{
    private readonly IDocumentStore? documentStore;
    private readonly ILogger<WorldRestoreService>? logger;

    public WorldRestoreService(IDocumentStore? documentStore = null, ILogger<WorldRestoreService>? logger = null)
    {
        this.documentStore = documentStore;
        this.logger = logger;
    }

    /// <inheritdoc />
    public async Task<WorldLoadResult> LoadAsync(
        PersistedWorldState snapshot,
        CancellationToken cancellationToken = default)
    {
        // Exhaustive by construction: a table edited into an incoherent state refuses the load here
        // rather than guarding nothing.
        WorldLoadCoverage.Validate();

        var notes = new List<string>();

        if (documentStore is null)
        {
            notes.Add("no document store: the world loaded from the snapshot alone; no entity document was read");
            logger?.LogWarning(
                "World load: no document store, so the entity documents were not read and the coverage " +
                "guard could only check its enumeration. The world loads from the snapshot's entity " +
                "collections.");
            return WorldLoadResult.Unchanged(snapshot, notes.ToArray());
        }

        await using var session = documentStore.LightweightSession();

        var genosDocuments = await session.Query<GenosDocument>().ToListAsync();
        var companyDocuments = await session.Query<CompanyDocument>().ToListAsync();

        var genosById = IndexByNetworkId(genosDocuments, document => document.NetworkId, notes, "GenosDocument");
        var companiesById = IndexByNetworkId(companyDocuments, document => document.NetworkId, notes, "CompanyDocument");

        var mergedFromCheckpoints = 0;
        var genosesSnapshotOnly = 0;
        var companiesSnapshotOnly = 0;

        // ---- genoses -------------------------------------------------------------------------------
        var genosIds = new HashSet<long>(snapshot.Genoses.Select(genos => (long)genos.NetworkId));
        foreach (var id in genosById.Keys)
            genosIds.Add(id);

        var genosByNetworkId = new Dictionary<long, PersistedGenos>(snapshot.Genoses.Count);
        foreach (var genos in snapshot.Genoses)
            genosByNetworkId.TryAdd((long)genos.NetworkId, genos);

        foreach (var networkId in genosIds)
        {
            genosByNetworkId.TryGetValue(networkId, out var record);
            genosById.TryGetValue(networkId, out var document);
            var name = document?.Name ?? record?.Name ?? string.Empty;
            var entity = DescribeGenos(networkId, name);

            var hasCheckpoint = document is { CheckpointTick: > 0 };
            if (record is null && !hasCheckpoint)
            {
                throw new WorldLoadCoverageException(
                    "genos",
                    entity,
                    "Needs",
                    "there is no snapshot record and no checkpointed document for it, so no carrier " +
                    "produces its needs, action, position or move state");
            }

            if (record is null)
            {
                // The document is the only source, and it cannot produce the components no fact states.
                throw new WorldLoadCoverageException(
                    "genos",
                    entity,
                    "Wallet",
                    "the snapshot has no record of it and no document carries Wallet (nor savings, " +
                    "consumption, pension, traits, birth linkage or employment) — those components are " +
                    "stated by no fact and by no checkpoint, so this entity cannot be built from the " +
                    "projection alone");
            }

            if (document is null)
            {
                // Still loadable: the snapshot carries every component. But the two sources disagree
                // about who exists, and that is exactly the silent kind of divergence to surface.
                genosesSnapshotOnly++;
                logger?.LogWarning(
                    "World load: {Entity} is in the snapshot and has no projection document; loading it " +
                    "from the snapshot. The projection and the world save disagree about who exists.",
                    entity);
                continue;
            }

            if (string.IsNullOrWhiteSpace(document.Name))
            {
                throw new WorldLoadCoverageException(
                    "genos", entity, "GenName", "its projection document carries no name");
            }

            if (hasCheckpoint && document.CheckpointTick > snapshot.Tick)
            {
                ApplyCheckpoint(record, document);
                mergedFromCheckpoints++;
            }
        }

        // ---- companies -----------------------------------------------------------------------------
        var companyIds = new HashSet<long>(snapshot.Companies.Select(company => (long)company.NetworkId));
        foreach (var id in companiesById.Keys)
            companyIds.Add(id);

        var companiesByNetworkId = new Dictionary<long, PersistedCompany>(snapshot.Companies.Count);
        foreach (var company in snapshot.Companies)
            companiesByNetworkId.TryAdd((long)company.NetworkId, company);

        foreach (var networkId in companyIds)
        {
            companiesByNetworkId.TryGetValue(networkId, out var record);
            companiesById.TryGetValue(networkId, out var document);
            var entity = DescribeCompany(networkId, document?.Name ?? record?.Name ?? string.Empty);

            if (record is null)
            {
                throw new WorldLoadCoverageException(
                    "company",
                    entity,
                    "CompanyAccount",
                    "the snapshot has no record of it and CompanyDocument carries no cycle counters, " +
                    "loss carry-forward or arrears-cycle history, so its account cannot be rebuilt");
            }

            if (document is null)
            {
                companiesSnapshotOnly++;
                logger?.LogWarning(
                    "World load: {Entity} is in the snapshot and has no projection document; loading it " +
                    "from the snapshot. The projection and the world save disagree about who exists.",
                    entity);
                continue;
            }

            if (string.IsNullOrWhiteSpace(document.Name))
            {
                throw new WorldLoadCoverageException(
                    "company", entity, "CompanyName", "its projection document carries no name");
            }
        }

        if (genosDocuments.Count == 0 && snapshot.Genoses.Count > 0)
        {
            logger?.LogCritical(
                "World load: the snapshot carries {GenosCount} genoses and there is not one GenosDocument. " +
                "The inline projections have not run over this store, so every volatile value would come " +
                "from the snapshot alone — which is complete today, and will not be once P2 stops the " +
                "blob carrying entities.",
                snapshot.Genoses.Count);
        }

        notes.Add($"genoses: {snapshot.Genoses.Count} snapshot record(s), {genosDocuments.Count} document(s), " +
                  $"{mergedFromCheckpoints} volatile merge(s) from a checkpoint newer than the snapshot, " +
                  $"{genosesSnapshotOnly} snapshot-only");
        notes.Add($"companies: {snapshot.Companies.Count} snapshot record(s), {companyDocuments.Count} document(s), " +
                  $"{companiesSnapshotOnly} snapshot-only");

        foreach (var line in WorldLoadCoverage.Describe())
            notes.Add("coverage " + line);

        logger?.LogInformation(
            "World load: {GenosCount} genoses ({Merged} volatile merge(s) from a checkpoint newer than the " +
            "snapshot, {SnapshotOnly} snapshot-only), {CompanyCount} companies; entity documents were read " +
            "and the coverage guard passed",
            snapshot.Genoses.Count,
            mergedFromCheckpoints,
            genosesSnapshotOnly + companiesSnapshotOnly,
            snapshot.Companies.Count);

        return new WorldLoadResult(snapshot, notes);
    }

    /// <summary>
    /// Copies the checkpointed volatile components onto the snapshot record. Only used when the document is
    /// <b>newer</b> than the snapshot (the blob is written every 30 s, the projection continuously), so this
    /// can only move a value forward in time.
    /// </summary>
    private static void ApplyCheckpoint(PersistedGenos record, GenosDocument document)
    {
        record.Hunger = document.Hunger;
        record.Energy = document.Energy;
        record.Hygiene = document.Hygiene;
        record.Bladder = document.Bladder;
        record.ActionType = document.CurrentAction;
        record.TimeRemaining = document.ActionTimeRemaining;
        record.X = document.X;
        record.Y = document.Y;
        record.HasTilePosition = document.HasTilePosition;
        record.TileX = document.TileX;
        record.TileY = document.TileY;
        record.SubTileX = document.SubTileX;
        record.SubTileY = document.SubTileY;
        record.HasMoveTarget = document.HasMoveTarget;
        record.MoveTargetX = document.MoveTargetX;
        record.MoveTargetY = document.MoveTargetY;
        record.MoveFromX = document.MoveFromX;
        record.MoveFromY = document.MoveFromY;
        record.MoveToX = document.MoveToX;
        record.MoveToY = document.MoveToY;
        record.MoveProgress = document.MoveProgress;
    }

    private static Dictionary<long, T> IndexByNetworkId<T>(
        IReadOnlyList<T> documents,
        Func<T, long> networkId,
        List<string> notes,
        string documentName)
    {
        var index = new Dictionary<long, T>(documents.Count);
        var collisions = 0;
        foreach (var document in documents)
        {
            if (!index.TryAdd(networkId(document), document))
                collisions++;
        }

        if (collisions > 0)
        {
            notes.Add($"{documentName}: {collisions} duplicate network id(s); the last document read wins");
            // Not a refusal: a duplicate is a projection bug, not a lost component — the loader still has
            // a value for every component, so refusing here would brick a loadable world.
        }

        return index;
    }

    private static string DescribeGenos(long networkId, string name) =>
        string.IsNullOrWhiteSpace(name) ? $"#{networkId}" : $"#{networkId} ({name})";

    private static string DescribeCompany(long networkId, string name) =>
        string.IsNullOrWhiteSpace(name) ? $"#{networkId}" : $"#{networkId} ({name})";
}
