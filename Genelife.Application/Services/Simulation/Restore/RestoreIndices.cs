using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Arch.Core;
using Arch.Core.Extensions;
using Genelife.Api.Appearance;
using Genelife.Api.Consumption;
using Genelife.Application.Causes;
using Genelife.Api.DTOs;
using Genelife.Api.Social;
using Genelife.Appearance;
using Genelife.Api.Persistence;
using Genelife.Api.Snapshots;
using Genelife.Api.Commands;
using Genelife.Api.Repositories;
using Genelife.Components.Company;
using Genelife.Components.Consumption;
using Genelife.Consumption;
using Genelife.Components.Employment;
using Genelife.Components.Family;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Life;
using Genelife.Components.Map;
using Genelife.Components.Player;
using Genelife.Components.Social;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Family;
using Genelife.Housing;
using Genelife.Life;
using Genelife.Map;
using Genelife.Map.Store;
using Genelife.Map.Store.Commands;
using Genelife.Messages.Events;
using Genelife.Player;
using Genelife.Social;
using Genelife.Application.Systems;
using Genelife.Values;
using Microsoft.Extensions.Logging;

namespace Genelife.Api.Services;

/// <summary>The derived indices and everything the map needs after the entities exist: index rebuilds, construction projects, placements, map events and movement requests.</summary>
internal sealed class RestoreIndices : RestoreStep
{
    public RestoreIndices(SimulationEngine engine, RestoredWorld restored) : base(engine, restored)
    {
    }

    /// <summary>Applies this step; the caller holds the world write lock.</summary>
    public void Apply()
    {
        var state = Restored.State;
        var networkIds = Restored.NetworkIds;
        var officeEntities = Restored.Offices;
        var schoolEntities = Restored.Schools;
        var propertyEntities = Restored.Properties;

        relationshipIndex.Rebuild(world!);
        relationshipCache.Clear();
        pregnancyIndex.Rebuild(world!);

        foreach (var project in state.ConstructionProjects)
        {
            var entity = world!.Create(new ConstructionProject
            {
                ProjectId = project.ProjectId,
                Developer = ResolveHousingOwner(project.DeveloperNetworkId),
                District = project.District,
                Tier = Enum.TryParse<HousingTier>(project.Tier, out var tier)
                    ? tier
                    : HousingTier.Basic,
                Units = project.Units,
                Cost = new Money(project.CostCents),
                PaidToDate = new Money(project.PaidToDateCents),
                MonthsRemaining = project.MonthsRemaining,
                TotalMonths = project.TotalMonths,
                StartedAtTick = project.StartedAtTick
            });
            var networkId = new NetworkId(project.ProjectId);
            world.Add(entity, networkId);
            networkIds.AllocateWithValue(entity, networkId);
        }

        RestorePlacements(state, propertyEntities, officeEntities, schoolEntities);
        EmitMapGenerated(state.Tick);
        EmitAllMapBuildings(state.Tick);
        RebuildMovementRequests();
    }

        protected TileCoord ResolveRestoredTile(PersistedGenos genos)
        {
            if (mapContext is null)
                return new TileCoord(genos.TileX, genos.TileY);

            var tile = genos.HasTilePosition
                ? new TileCoord(genos.TileX, genos.TileY)
                : mapContext.Options.ToTile(genos.X, genos.Y);

            if (!mapContext.Options.Bounds.Contains(tile) || !mapContext.Map.IsWalkable(tile))
                tile = MapSpawner.FindSpawn(mapContext, genos.NetworkId);

            return tile;
        }

        private void RestorePlacements(
            PersistedWorldState state,
            Dictionary<ulong, Entity> properties,
            Dictionary<ulong, Entity> offices,
            Dictionary<ulong, Entity> schools)
        {
            if (mapContext is null || world is null)
                return;

            var entities = new Dictionary<ulong, Entity>();
            foreach (var pair in properties)
                entities[pair.Key] = pair.Value;
            foreach (var pair in offices)
                entities[pair.Key] = pair.Value;
            foreach (var pair in schools)
                entities[pair.Key] = pair.Value;

            foreach (var persisted in state.Placements)
            {
                if (!entities.TryGetValue(persisted.NetworkId, out var entity) || !world.IsAlive(entity))
                    continue;
                if (world.Has<Placement>(entity))
                    continue;

                var kind = Enum.TryParse<BuildingKind>(persisted.Kind, out var parsedKind)
                    ? parsedKind
                    : BuildingKind.Residential;
                var placement = new Placement(
                    new TileCoord(persisted.X, persisted.Y),
                    new Footprint(persisted.Width, persisted.Height),
                    new TileCoord(persisted.EntryX, persisted.EntryY),
                    kind,
                    persisted.Rotation);

                var result = mapContext.Placement.RestorePlacement(
                    entity,
                    new NetworkId(persisted.NetworkId),
                    placement);
                if (!result.Success)
                    throw new InvalidOperationException(
                        $"Map restore rejected building {persisted.NetworkId}: {result.Error} {result.Message}");
            }

            foreach (var pair in entities.OrderBy(pair => pair.Key))
            {
                var entity = pair.Value;
                if (!world.IsAlive(entity) || world.Has<Placement>(entity))
                    continue;

                var networkId = new NetworkId(pair.Key);
                BuildingKind kind;
                Footprint footprint;
                string district;

                if (world.Has<Property>(entity))
                {
                    var property = world.Get<Property>(entity);
                    kind = property.IsShelter ? BuildingKind.Civic : BuildingKind.Residential;
                    footprint = BuildingFootprints.ForProperty(property.UnitCount, property.IsShelter);
                    district = property.District;
                }
                else if (world.Has<Office>(entity))
                {
                    var office = world.Get<Office>(entity);
                    kind = BuildingKind.Office;
                    footprint = BuildingFootprints.ForOffice(office.Capacity);
                    district = "Central";
                }
                else if (world.Has<School>(entity))
                {
                    var school = world.Get<School>(entity);
                    kind = BuildingKind.School;
                    footprint = BuildingFootprints.ForSchool(school.Capacity);
                    district = school.District;
                }
                else
                {
                    continue;
                }

                var result = mapContext.Placement.TryPlace(entity, networkId, kind, footprint, district);
                if (!result.Success)
                    throw new InvalidOperationException(
                        $"Map migration could not place building {pair.Key}: {result.Error} {result.Message}");
            }

            var issues = mapContext.Map.Reconcile(world);
            if (issues.Count > 0)
                throw new InvalidOperationException(
                    "Map restore verification failed: " +
                    string.Join("; ", issues.Take(10).Select(issue => $"{issue.Code}: {issue.Message}")));
        }
}
