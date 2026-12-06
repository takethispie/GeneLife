using Arch.Core;
using Arch.Core.Extensions;
using Genelife.Components.Company;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Enums;
using Genelife.Economy;
using Genelife.Map;
using Genelife.Values;

namespace Genelife.Housing;

/// <summary>
/// Creates the initial housing stock for a world. Used by migration, the admin
/// seed command and scenario harnesses.
/// </summary>
public static class HousingBootstrap
{
    public static int CreateStock(
        World world,
        EconomyContext economy,
        long tick,
        string district = "Central",
        IReadOnlyList<Entity>? landlords = null,
        MapContext? map = null)
    {
        var created = 0;
        created += landlords is { Count: > 0 }
            ? CreateDistributedProperty(world, economy, district, HousingTier.Basic, 30, landlords, 0.6f, 0.5f, tick, map)
            : CreateProperty(world, economy, district, HousingTier.Basic, 30, 0.6f, 0.5f, tick, map: map);
        created += CreateProperty(world, economy, district, HousingTier.Comfortable, 12, 0.8f, 0.65f, tick, map: map);
        created += CreateProperty(world, economy, district, HousingTier.Luxury, 3, 0.95f, 0.8f, tick, map: map);
        created += CreateShelter(world, economy, district, 6, tick, map);
        return created;
    }

    /// <summary>
    /// Splits a unit block across landlords so rental income reaches several
    /// company accounts instead of concentrating in a single owner.
    /// </summary>
    public static int CreateDistributedProperty(
        World world,
        EconomyContext economy,
        string district,
        HousingTier tier,
        int unitCount,
        IReadOnlyList<Entity> landlords,
        float condition,
        float neighbourhood,
        long tick,
        MapContext? map = null)
    {
        if (unitCount <= 0 || landlords.Count == 0)
            return 0;

        var created = 0;
        var baseUnits = unitCount / landlords.Count;
        var remainder = unitCount % landlords.Count;
        for (var i = 0; i < landlords.Count; i++)
        {
            var count = baseUnits + (i < remainder ? 1 : 0);
            if (count <= 0)
                continue;

            var owner = landlords[i];
            var ownerName = world.IsAlive(owner) && world.Has<CompanyName>(owner)
                ? world.Get<CompanyName>(owner).Name
                : $"Owner {i + 1}";
            created += CreateProperty(
                world,
                economy,
                district,
                tier,
                count,
                condition,
                neighbourhood,
                tick,
                owner: owner,
                name: $"{district} {tier} ({ownerName})",
                map: map);
        }

        return created;
    }

    public static int CreateProperty(
        World world,
        EconomyContext economy,
        string district,
        HousingTier tier,
        int unitCount,
        float condition,
        float neighbourhood,
        long tick,
        Entity owner = default,
        string? name = null,
        MapContext? map = null)
    {
        if (unitCount <= 0)
            return 0;

        var property = world.Create(new Property(
            name ?? $"{district} {tier}",
            district,
            owner,
            unitCount,
            condition,
            neighbourhood,
            economy.HousingOptions.DefaultPropertyUpkeep,
            tier == HousingTier.Shelter));
        var propertyId = economy.Housing.AllocateNetworkId(property);
        economy.Housing.AddProperty(property, owner);

        if (map is not null)
        {
            var footprint = BuildingFootprints.ForProperty(unitCount, tier == HousingTier.Shelter);
            var kind = tier == HousingTier.Shelter ? BuildingKind.Civic : BuildingKind.Residential;
            var placement = map.Placement.TryPlace(property, propertyId, kind, footprint, district);
            if (!placement.Success)
            {
                throw new InvalidOperationException(
                    $"Unable to place {tier} property in {district}: {placement.Error} {placement.Message}");
            }
        }

        var built = new List<(Entity Unit, NetworkId NetworkId)>(unitCount);
        for (var i = 0; i < unitCount; i++)
        {
            var unit = world.Create(new HousingUnit(
                property,
                $"{propertyId.Value}-{i + 1}",
                tier,
                HousingTierPolicy.Capacity(tier),
                HousingTierPolicy.BaseRent(tier),
                condition,
                isVacant: true,
                owner: Entity.Null,
                purchasePrice: HousingTierPolicy.PurchasePrice(tier)));
            built.Add((unit, economy.Housing.AllocateNetworkId(unit)));
            economy.Housing.AddUnit(unit, property);
        }

        // P1e: the property document's one creation fact, emitted BEFORE the units it holds so the fold sees
        // the property before the units that name it. The owner id is the owner entity's network id — it was
        // written as 0 here, so a generated property's document would have named no owner at all.
        economy.Emit(new Messages.Events.PropertyCreated(
            propertyId.Value,
            OwnerNetworkId(economy, owner),
            world.Get<Property>(property).Name,
            district,
            unitCount,
            tier.ToString(),
            tick,
            condition,
            neighbourhood,
            economy.HousingOptions.DefaultPropertyUpkeep.Cents));

        // P1e: one fact per unit — the ids the property's count cannot name (see HousingUnitBuilt).
        foreach (var (unit, networkId) in built)
        {
            var data = world.Get<HousingUnit>(unit);
            economy.Emit(new Messages.Events.HousingUnitBuilt(
                networkId.Value,
                propertyId.Value,
                data.UnitNumber,
                data.Tier.ToString(),
                data.Capacity,
                data.BaseRent.Cents,
                data.Condition,
                data.PurchasePrice.Cents,
                tick));
        }

        return unitCount;
    }

    /// <summary>
    /// The network id a property's owner is named by, or 0 for the municipality. A property's owner is a
    /// company or a household, and its id is what <c>PersistedProperty.OwnerNetworkId</c> carries — so the
    /// fact has to name it too, or the load cannot resolve the owner back to an entity (P1e).
    /// </summary>
    private static ulong OwnerNetworkId(EconomyContext economy, Entity owner)
    {
        if (owner == default || owner == Entity.Null)
            return 0;
        return economy.Housing.NetworkIdByEntity.TryGetValue(owner, out var networkId)
            ? networkId.Value
            : 0;
    }

    public static int CreateShelter(
        World world,
        EconomyContext economy,
        string district,
        int beds,
        long tick,
        MapContext? map = null) =>
        CreateProperty(world, economy, district, HousingTier.Shelter, beds, 0.2f, 0.3f, tick, map: map);
}
