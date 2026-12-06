using Arch.Core;
using Arch.Core.Extensions;
using Genelife.Api.Models;
using Genelife.Api.Persistence;
using Genelife.Components.Company;
using Genelife.Components.Employment;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Map;
using Genelife.Enums;
using Genelife.Map;
using Marten;
using Microsoft.Extensions.Logging;

namespace Genelife.Api.Services;

public sealed record WorldSaveBatch(
    IReadOnlyList<GenosDocument> Genoses,
    IReadOnlyList<CompanyDocument> Companies) : IWorldSaveBatch;

public class WorldSaveService : IWorldPersistence
{
    private readonly IDocumentStore? documentStore;
    private readonly ILogger<WorldSaveService>? logger;
    private readonly IDocumentWriteCoordinator writeCoordinator;

    public WorldSaveService(
        IDocumentStore? documentStore = null,
        ILogger<WorldSaveService>? logger = null,
        IDocumentWriteCoordinator? writeCoordinator = null)
    {
        this.documentStore = documentStore;
        this.logger = logger;
        this.writeCoordinator = writeCoordinator ?? new DocumentWriteCoordinator();
    }

    public WorldSaveBatch Build(World world, EmploymentIndex employmentIndex)
    {
        // One pass over the world's entities, fed to the same incremental builder the
        // periodic save uses. Build and the sliced path therefore cannot drift: the
        // batch is defined in exactly one place.
        var entities = new List<Entity>(world.Size);
        var allEntities = new QueryDescription();
        world.Query(in allEntities, (Entity entity) => entities.Add(entity));

        var builder = new BatchBuilder(world, employmentIndex);
        builder.AddEntities(entities.ToArray());
        return (WorldSaveBatch)builder.Complete();
    }
    private static long NetworkIdOf(World world, Entity entity) =>
        world.IsAlive(entity) && world.Has<NetworkId>(entity)
            ? (long)world.Get<NetworkId>(entity).Value
            : 0;

    /// <summary>
    /// Network id of a placed building entity, or 0 when the entity is missing, dead,
    /// unplaced or unregistered. Mirrors <c>SimulationEngine.BuildGenosSnapshots</c> so the
    /// persisted read model and the live snapshot agree; the caller maps 0 to a null client field.
    /// </summary>
    private static long BuildingNetworkIdOf(World world, Entity building)
    {
        if (building == Entity.Null || !world.IsAlive(building) || !world.Has<Placement>(building))
            return 0;

        return NetworkIdOf(world, building);
    }

    private static string? Blank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    public async Task SaveAsync(World world, EmploymentIndex employmentIndex)
    {
        if (documentStore == null)
        {
            logger?.LogInformation("No document store available; skipping world save");
            return;
        }

        await SaveBatchAsync(Build(world, employmentIndex));
    }

    public async Task SaveBatchAsync(WorldSaveBatch batch)
    {
        if (documentStore == null)
        {
            logger?.LogInformation("No document store available; skipping world save");
            return;
        }

        // The world-store generation this batch belongs to, read before the batch's documents are looked up.
        // A world reset bumps it under the same gate; a save captured before the bump belongs to the replaced
        // world and is discarded rather than written into the store the reset re-created.
        var generation = writeCoordinator.Generation;

        // Serialised against the simulation event writer: both upsert the same
        // mt_doc_genosdocument rows, and unguarded concurrent upserts deadlock
        // (40P01). See DocumentWriteCoordinator for why this is the fix.
        await writeCoordinator.ExecuteAsync(async cancellationToken =>
        {
            await using var session = documentStore.LightweightSession();

            // P1c: the save REFRESHES a genos document, it does not replace it. A document is a projection
            // of facts and the checkpoint (docs/plans/event-sourced-world-state.md §3.2), and the loader
            // reads every genos component from it; a blind upsert of a freshly built row would blank the
            // columns the projection owns (wallet, traits, lifecycle, employment, the checkpoint) once every
            // 30 s, and the next load would read zeros. So the columns the save owns — the read model's
            // display and household links — are copied onto the stored document and everything else is
            // left as the projection wrote it.
            var stored = (await session.Query<GenosDocument>().ToListAsync(cancellationToken))
                .ToDictionary(document => document.Id);

            foreach (var doc in batch.Genoses)
            {
                if (!stored.TryGetValue(doc.Id, out var current))
                {
                    session.Store(doc);
                    continue;
                }

                current.Name = doc.Name;
                current.IsPlayerControlled = doc.IsPlayerControlled;
                current.PlayerId = doc.PlayerId;
                current.HouseholdNetworkId = doc.HouseholdNetworkId;
                current.HousingUnitNetworkId = doc.HousingUnitNetworkId;
                current.HousingBuildingNetworkId = doc.HousingBuildingNetworkId;
                current.WorkplaceBuildingNetworkId = doc.WorkplaceBuildingNetworkId;
                current.JobPosition = doc.JobPosition;
                current.HousingUnitNumber = doc.HousingUnitNumber;
                current.Tenure = doc.Tenure;
                current.HousingTier = doc.HousingTier;
                current.SkinTone = doc.SkinTone;
                current.FaceShape = doc.FaceShape;
                current.HairColor = doc.HairColor;
                current.HairStyle = doc.HairStyle;
                current.EyeColor = doc.EyeColor;
                current.BodyFrame = doc.BodyFrame;
                current.HeightScale = doc.HeightScale;
                current.AgeBand = doc.AgeBand;
                current.Expression = doc.Expression;
                current.UpdatedAt = doc.UpdatedAt;
                session.Store(current);
            }

            // P1g: the save REFRESHES a company document too, and for the same reason it refreshes a genos's. Since
            // P1g the company row is a projection of facts — its account is the fold of the company's ledger legs,
            // payroll cycles, revenue, office costs, tax assessments and solvency assessments (see
            // CompanyDocument) — so a blind upsert of a freshly built row would blank every one of those columns
            // every 30 s and the next load would read a company with no money, no arrears and no cycle. Only the two
            // read-model display columns the save owns are copied onto the stored row.
            var storedCompanies = (await session.Query<CompanyDocument>().ToListAsync(cancellationToken))
                .ToDictionary(document => document.Id);

            foreach (var doc in batch.Companies)
            {
                if (!storedCompanies.TryGetValue(doc.Id, out var current))
                {
                    // No row yet: the creation fact has not been folded (a company created seconds ago, or a world
                    // whose events are still queued). Deliberately NOT stored from the batch: the batch is the
                    // read model's row and carries only the columns the save knows, while the row is now the
                    // company's whole account — storing it would write a company with no cycle counters and the
                    // load would refuse it (CompanyDocument.HasAccount). The fold creates it from
                    // company_created a moment later.
                    continue;
                }

                current.EmployeeCount = doc.EmployeeCount;
                current.OfficeCount = doc.OfficeCount;
                current.UpdatedAt = doc.UpdatedAt;
                session.Store(current);
            }

            await session.SaveChangesAsync(cancellationToken);
        }, generation);

        logger?.LogInformation("World saved to Marten: {GenosCount} genoses, {CompanyCount} companies",
            batch.Genoses.Count, batch.Companies.Count);
    }

    IWorldSaveBatch? IWorldPersistence.Build(World world, EmploymentIndex employmentIndex) =>
        Build(world, employmentIndex);

    IWorldSaveBatchBuilder IWorldPersistence.BeginBuild(World world, EmploymentIndex employmentIndex) =>
        new BatchBuilder(world, employmentIndex);

    Task IWorldPersistence.SaveBatchAsync(IWorldSaveBatch batch) =>
        SaveBatchAsync((WorldSaveBatch)batch);

    /// <summary>
    /// Builds the batch a slice of entities at a time. The periodic world save feeds it
    /// one bounded slice per tick so the world lock is never held for the whole world
    /// (which froze the in-game clock for hundreds of milliseconds per save). Company
    /// rows are deferred to <see cref="Complete"/> because their office count is a
    /// cross-entity aggregate that is only final once every slice has landed.
    /// </summary>
    private sealed class BatchBuilder : IWorldSaveBatchBuilder
    {
        private readonly World world;
        private readonly EmploymentIndex employmentIndex;
        private readonly List<GenosDocument> genoses = new();
        private readonly List<CompanyDocument> companies = new();
        private readonly List<Entity> companyEntities = new();
        private readonly Dictionary<Entity, int> officesByCompany = new();

        public BatchBuilder(World world, EmploymentIndex employmentIndex)
        {
            this.world = world;
            this.employmentIndex = employmentIndex;
        }

        public void AddEntities(ReadOnlySpan<Entity> entities)
        {
            foreach (var entity in entities)
            {
                if (!world.IsAlive(entity))
                    continue;

                if (world.TryGet<Office>(entity, out var office))
                {
                    if (!office.IsClosed)
                        officesByCompany[office.Company] = officesByCompany.GetValueOrDefault(office.Company) + 1;
                }

                AddGenos(entity);

                if (world.Has<CompanyName>(entity) && world.Has<NetworkId>(entity))
                    companyEntities.Add(entity);
            }
        }

        private void AddGenos(Entity entity)
        {
            if (!world.Has<GenName>(entity) ||
                !world.Has<Needs>(entity) ||
                !world.Has<CurrentAction>(entity) ||
                !world.Has<NetworkId>(entity))
            {
                return;
            }

            var name = world.Get<GenName>(entity);
            var needs = world.Get<Needs>(entity);
            var action = world.Get<CurrentAction>(entity);
            var nid = world.Get<NetworkId>(entity);

            long householdNetworkId = 0;
            long unitNetworkId = 0;
            long housingBuildingNetworkId = 0;
            var housingUnitNumber = (string?)null;
            long workplaceBuildingNetworkId = 0;
            var jobPosition = (string?)null;
            var tenure = string.Empty;
            var housingTier = string.Empty;
            if (world.TryGet<HouseholdMember>(entity, out var member))
            {
                householdNetworkId = NetworkIdOf(world, member.Household);
                if (world.TryGet<Household>(member.Household, out var household))
                    tenure = household.Tenure.ToString();
            }
            if (world.TryGet<Residence>(entity, out var residence))
            {
                unitNetworkId = NetworkIdOf(world, residence.Unit);
                if (world.TryGet<HousingUnit>(residence.Unit, out var unit))
                {
                    housingTier = unit.Tier.ToString();
                    housingUnitNumber = Blank(unit.UnitNumber);
                    housingBuildingNetworkId = BuildingNetworkIdOf(world, unit.Property);
                }
            }

            // Occupancy panel links, mirroring SimulationEngine.BuildGenosSnapshots so the
            // persisted read model and the live snapshot agree. The building ids resolve through
            // the network-id registry and collapse an unresolvable building to 0 (the caller maps
            // it to a null client field); the string fields collapse blanks to null the same way.
            if (world.TryGet<Employee>(entity, out var employment))
            {
                workplaceBuildingNetworkId = BuildingNetworkIdOf(world, employment.Office);
                jobPosition = Blank(employment.Position);
            }

            var x = 0f;
            var y = 0f;
            var tileX = 0;
            var tileY = 0;
            if (world.TryGet<Location>(entity, out var location))
            {
                x = MathF.Round(location.Position.X, 2);
                y = MathF.Round(location.Position.Y, 2);
            }
            if (world.TryGet<TilePosition>(entity, out var tilePosition))
            {
                tileX = tilePosition.Tile.X;
                tileY = tilePosition.Tile.Y;
            }

            GenosDocument document = new()
            {
                Id = DocumentIds.ForNetworkId(nid.Value),
                NetworkId = (long)nid.Value,
                Name = name.Name,
                Age = world.TryGet<Alive>(entity, out var alive) ? alive.Age : 18,
                Hunger = needs.Hunger,
                Energy = needs.Energy,
                Hygiene = needs.Hygiene,
                Bladder = needs.Bladder,
                CurrentAction = action.Type.ToString(),
                ActionTimeRemaining = action.TimeRemaining,
                IsPlayerControlled = world.Has<PlayerControlled>(entity),
                PlayerId = world.TryGet<PlayerControlled>(entity, out var pc) ? pc.PlayerId : null,
                HouseholdNetworkId = householdNetworkId,
                HousingUnitNetworkId = unitNetworkId,
                HousingBuildingNetworkId = housingBuildingNetworkId,
                WorkplaceBuildingNetworkId = workplaceBuildingNetworkId,
                JobPosition = jobPosition,
                HousingUnitNumber = housingUnitNumber,
                X = x,
                Y = y,
                TileX = tileX,
                TileY = tileY,
                Tenure = tenure,
                HousingTier = housingTier,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };

            if (Genelife.Api.Appearance.AppearanceMapper.TryDerive(world, entity, out var appearance))
            {
                var dto = Genelife.Api.Appearance.AppearanceMapper.ToDto(appearance);
                document.SkinTone = dto.SkinTone;
                document.FaceShape = dto.FaceShape;
                document.HairColor = dto.HairColor;
                document.HairStyle = dto.HairStyle;
                document.EyeColor = dto.EyeColor;
                document.BodyFrame = dto.BodyFrame;
                document.HeightScale = dto.HeightScale;
                document.AgeBand = dto.AgeBand;
                document.Expression = dto.Expression;
                document.AppearanceVersion = dto.AppearanceVersion;
            }

            genoses.Add(document);
        }

        public IWorldSaveBatch Complete()
        {
            foreach (var entity in companyEntities)
            {
                if (!world.IsAlive(entity))
                    continue;

                var name = world.Get<CompanyName>(entity);
                var nid = world.Get<NetworkId>(entity);

                var document = new CompanyDocument
                {
                    Id = DocumentIds.ForNetworkId(nid.Value),
                    NetworkId = (long)nid.Value,
                    Name = name.Name,
                    EmployeeCount = employmentIndex.CountEmployees(entity),
                    OfficeCount = officesByCompany.GetValueOrDefault(entity),
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                };

                if (world.TryGet<CompanyAccount>(entity, out var account))
                {
                    var financials = CompanyFinancialSnapshot.From(account);
                    document.Balance = financials.Balance;
                    document.ReservedForPayroll = financials.ReservedForPayroll;
                    document.Arrears = financials.Arrears;
                    document.RevenueLastCycle = financials.RevenueLastCycle;
                    document.WagesLastCycle = financials.WagesLastCycle;
                    document.Solvency = financials.Solvency;
                }

                companies.Add(document);
            }

            return new WorldSaveBatch(genoses, companies);
        }
    }
}
