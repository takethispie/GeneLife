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
        var genoses = new List<GenosDocument>();

        var genosQuery = new QueryDescription().WithAll<GenName, Needs, CurrentAction, NetworkId>();
        world.Query(in genosQuery, (Entity entity, ref GenName name, ref Needs needs, ref CurrentAction action, ref NetworkId nid) =>
        {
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
        });

        var companies = new List<CompanyDocument>();

        var officesByCompany = CompanyOfficeCounter.CountOpenByCompany(world);

        var companyQuery = new QueryDescription().WithAll<CompanyName, NetworkId>();
        world.Query(in companyQuery, (Entity entity, ref CompanyName name, ref NetworkId nid) =>
        {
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
        });

        return new WorldSaveBatch(genoses, companies);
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

        // Serialised against the simulation event writer: both upsert the same
        // mt_doc_genosdocument rows, and unguarded concurrent upserts deadlock
        // (40P01). See DocumentWriteCoordinator for why this is the fix.
        await writeCoordinator.ExecuteAsync(async cancellationToken =>
        {
            await using var session = documentStore.LightweightSession();

            foreach (var doc in batch.Genoses)
                session.Store(doc);

            foreach (var doc in batch.Companies)
                session.Store(doc);

            await session.SaveChangesAsync(cancellationToken);
        });

        logger?.LogInformation("World saved to Marten: {GenosCount} genoses, {CompanyCount} companies",
            batch.Genoses.Count, batch.Companies.Count);
    }

    IWorldSaveBatch? IWorldPersistence.Build(World world, EmploymentIndex employmentIndex) =>
        Build(world, employmentIndex);

    Task IWorldPersistence.SaveBatchAsync(IWorldSaveBatch batch) =>
        SaveBatchAsync((WorldSaveBatch)batch);
}
