using System.Diagnostics;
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

/// <summary>
/// The per-building map read models: the building status list and its detail forms,
/// the health and viewport summaries, the unplaced-building report, and the per-building
/// revision counters behind cache-friendly DETAIL reads.
/// <para>
/// Assumes the caller holds the engine lock: every member is invoked from a
/// <c>SimulationEngine</c> lock scope, and this class never takes the lock itself.
/// </para>
/// </summary>
internal sealed class MapBuildingReaders
{
    private readonly SimulationEngine engine;

    public MapBuildingReaders(SimulationEngine engine) => this.engine = engine;

    // Per-building revision (card t_6090bf22): one int per building, bumped by the first DETAIL
    // read that observes an attribute change. Guarded by revisionGate because /api/data builds
    // statuses under the shared READ lock, so two readers can reach this together.
    private readonly Dictionary<ulong, BuildingRevision> buildingRevisions = new();
    private readonly object revisionGate = new();

    private World? world => engine.WorldUnlocked;
    private MapContext? mapContext => engine.MapContextUnlocked;
    private NetworkIdRegistry networkIds => engine.NetworkIdsUnlocked;

    /// <summary>One per-building revision counter: the attribute fingerprint it was last observed at, and the int.</summary>
    private readonly record struct BuildingRevision(string Fingerprint, int Value);

    /// <summary>Forgets every revision — the world that owned them is gone (Initialize/Shutdown).</summary>
    public void ClearRevisions() => buildingRevisions.Clear();

    public List<MapUnplacedBuildingStatus> BuildUnplacedBuildings()
    {
        var result = new List<MapUnplacedBuildingStatus>();
        if (world is null)
            return result;

        var properties = new QueryDescription().WithAll<Property, NetworkId>().WithNone<Placement>();
        world.Query(in properties, (ref Property property, ref NetworkId id) =>
        {
            var footprint = BuildingFootprints.ForProperty(property.UnitCount, property.IsShelter);
            result.Add(new MapUnplacedBuildingStatus
            {
                NetworkId = id.Value,
                Kind = property.IsShelter ? BuildingKind.Civic.ToString() : BuildingKind.Residential.ToString(),
                Name = property.Name,
                District = property.District,
                Width = footprint.Width,
                Height = footprint.Height
            });
        });

        var offices = new QueryDescription().WithAll<Office, NetworkId>().WithNone<Placement>();
        world.Query(in offices, (ref Office office, ref NetworkId id) =>
        {
            var footprint = BuildingFootprints.ForOffice(office.Capacity);
            result.Add(new MapUnplacedBuildingStatus
            {
                NetworkId = id.Value,
                Kind = BuildingKind.Office.ToString(),
                Name = office.OfficeName,
                District = "Central",
                Width = footprint.Width,
                Height = footprint.Height
            });
        });

        var schools = new QueryDescription().WithAll<School, NetworkId>().WithNone<Placement>();
        world.Query(in schools, (ref School school, ref NetworkId id) =>
        {
            var footprint = BuildingFootprints.ForSchool(school.Capacity);
            result.Add(new MapUnplacedBuildingStatus
            {
                NetworkId = id.Value,
                Kind = BuildingKind.School.ToString(),
                Name = school.Name,
                District = school.District,
                Width = footprint.Width,
                Height = footprint.Height
            });
        });

        return result.OrderBy(building => building.NetworkId).ToList();
    }

    public MapHealthStatus BuildMapHealth()
    {
        if (mapContext is null || world is null)
            return new MapHealthStatus();

        var issues = mapContext.Map.Reconcile(world);
        return new MapHealthStatus
        {
            Issues = issues.Count,
            Items = issues.Select(issue => new MapIssueStatus
            {
                NetworkId = issue.NetworkId,
                Code = issue.Code,
                Message = issue.Message,
                X = issue.Tile?.X,
                Y = issue.Tile?.Y
            }).ToList()
        };
    }

    public MapViewportStatus? BuildMapViewport(int minX, int minY, int maxX, int maxY)
    {
        if (mapContext is null)
            return null;

        var bounds = new MapBounds(minX, minY, maxX, maxY);
        if (!mapContext.Options.Bounds.Contains(bounds) || bounds.Area > 4096)
            return null;

        var map = mapContext.Map;
        var result = new MapViewportStatus
        {
            MinX = minX,
            MinY = minY,
            MaxX = maxX,
            MaxY = maxY
        };

        foreach (var id in map.BuildingsInBounds(bounds).OrderBy(id => id.Value))
        {
            if (map.TryGetPlacement(id, out var placement))
                result.Buildings.Add(BuildMapBuilding(id, placement));
        }

        if (world is not null)
        {
            for (var y = minY; y <= maxY; y++)
            {
                for (var x = minX; x <= maxX; x++)
                {
                    var flags = map.FlagsAt(new TileCoord(x, y));
                    if (flags == TileFlags.None)
                        continue;
                    result.Tiles.Add(new MapTileStatus { X = x, Y = y, Flags = flags.ToString() });
                }
            }
        }

        return result;
    }

    public MapBuildingStatus? BuildMapBuilding(ulong networkId)
    {
        if (mapContext is null || !mapContext.Map.TryGetPlacement(new NetworkId(networkId), out var placement))
            return null;
        return BuildMapBuilding(new NetworkId(networkId), placement);
    }

    /// <summary>
    /// The batch detail read (card t_6090bf22): the statuses of exactly the ids asked for, under ONE
    /// write lock. Unknown ids are skipped rather than 404'd. It deliberately does NOT run the
    /// placement reconcile that <see cref="BuildMapStatus"/> does — a hover prefetch asks for a
    /// handful of ids and must not pay a whole-map health scan for each one.
    /// </summary>
    public List<MapBuildingStatus> BuildMapBuildings(IReadOnlyList<ulong> ids)
    {
        var result = new List<MapBuildingStatus>(ids.Count);
        if (mapContext is null)
            return result;

        var seen = new HashSet<ulong>();
        foreach (var id in ids)
        {
            if (id == 0 || !seen.Add(id))
                continue;

            var networkId = new NetworkId(id);
            if (mapContext.Map.TryGetPlacement(networkId, out var placement))
                result.Add(BuildMapBuilding(networkId, placement));
        }

        return result;
    }

    internal MapBuildingStatus BuildMapBuilding(NetworkId networkId, Placement placement)
    {
        var status = new MapBuildingStatus
        {
            NetworkId = networkId.Value,
            Kind = placement.Kind.ToString(),
            Name = placement.Kind.ToString(),
            District = string.Empty,
            X = placement.Anchor.X,
            Y = placement.Anchor.Y,
            Width = placement.Footprint.Width,
            Height = placement.Footprint.Height,
            EntryX = placement.Entry.X,
            EntryY = placement.Entry.Y
        };

        // The fingerprint covers the building's COMPONENT attributes, not merely the fields this
        // DTO happens to carry today, so a write to a not-yet-published attribute (condition today;
        // floors/residents when they land) still moves the revision.
        var fingerprint = "missing";
        if (world is null || networkIds.TryGetEntity(networkId, out var entity) is false || !world.IsAlive(entity))
        {
            status.Revision = ObserveRevision(networkId.Value, fingerprint);
            return status;
        }

        // Occupant places the building must house: units/beds for a property or shelter, seats for
        // an office, pupils for a school. With the kind and the footprint it is the whole input of
        // the published floor count.
        int? places = null;

        if (world.Has<Property>(entity))
        {
            var property = world.Get<Property>(entity);
            status.Name = property.Name;
            status.District = property.District;
            places = property.UnitCount;
            if (property.Owner != Entity.Null && world.IsAlive(property.Owner) &&
                networkIds.TryGetNetworkId(property.Owner, out var ownerId))
                status.OwnerNetworkId = ownerId.Value;
        }
        else if (world.Has<Office>(entity))
        {
            var office = world.Get<Office>(entity);
            status.Name = office.OfficeName;
            status.District = "Central";
            places = office.Capacity;
            if (world.IsAlive(office.Company) &&
                networkIds.TryGetNetworkId(office.Company, out var companyId))
                status.OwnerNetworkId = companyId.Value;
        }
        else if (world.Has<School>(entity))
        {
            var school = world.Get<School>(entity);
            status.Name = school.Name;
            status.District = school.District;
            places = school.Capacity;
        }

        // The storey count is derived, never stored: kind + placed footprint + the places the
        // building must house (card t_059c0c14). A building whose component we could not read
        // publishes null rather than a fabricated 0.
        if (places is int occupantPlaces)
            status.Floors = BuildingFloors.For(placement.Kind, placement.Footprint, occupantPlaces);

        fingerprint = BuildingFingerprint(world, entity, placement);
        status.Revision = ObserveRevision(networkId.Value, fingerprint);
        return status;
    }

    /// <summary>
    /// A stable fingerprint of every attribute a building carries — the change detector behind the
    /// per-building revision (card t_6090bf22). Culture-invariant, so the same world fingerprints
    /// identically on every machine.
    ///
    /// <para>It covers the PLACEMENT as well as the component: kind and footprint are published
    /// (Width/Height) and are the inputs of the derived floor count, so a re-placement must move the
    /// revision even though no component field changed.</para>
    /// </summary>
    private static string BuildingFingerprint(World world, Entity entity, Placement placement)
    {
        var text = new StringBuilder(160);
        if (world.Has<Property>(entity))
        {
            var property = world.Get<Property>(entity);
            text.Append("Property|").Append(property.Name)
                .Append('|').Append(property.District)
                .Append('|').Append(property.Owner.Id)
                .Append('|').Append(property.UnitCount.ToString(CultureInfo.InvariantCulture))
                .Append('|').Append(property.Condition.ToString("R", CultureInfo.InvariantCulture))
                .Append('|').Append(property.NeighbourhoodScore.ToString("R", CultureInfo.InvariantCulture))
                .Append('|').Append(property.MonthlyUpkeep.Cents.ToString(CultureInfo.InvariantCulture))
                .Append('|').Append(property.IsShelter);
        }
        else if (world.Has<Office>(entity))
        {
            var office = world.Get<Office>(entity);
            text.Append("Office|").Append(office.OfficeName)
                .Append('|').Append(office.Company.Id)
                .Append('|').Append(office.Capacity.ToString(CultureInfo.InvariantCulture))
                .Append('|').Append(office.OperatingCostPerCycle.Cents.ToString(CultureInfo.InvariantCulture))
                .Append('|').Append(office.SeatsUsed.ToString(CultureInfo.InvariantCulture))
                .Append('|').Append(office.IsClosed);
        }
        else if (world.Has<School>(entity))
        {
            var school = world.Get<School>(entity);
            text.Append("School|").Append(school.Name)
                .Append('|').Append(school.District)
                .Append('|').Append(school.Capacity.ToString(CultureInfo.InvariantCulture))
                .Append('|').Append(school.Quality.ToString("R", CultureInfo.InvariantCulture))
                .Append('|').Append(school.Emphasis.ToString())
                .Append('|').Append(school.MonthlyCost.Cents.ToString(CultureInfo.InvariantCulture))
                .Append('|').Append(school.Owner.Id)
                .Append('|').Append(school.Enrolled.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            text.Append("none");
        }

        // Kind and footprint are published (as Kind/Width/Height) and they decide the derived
        // floor count, so they belong in the fingerprint too.
        text.Append("|map:").Append(placement.Kind.ToString())
            .Append('|').Append(placement.Footprint.Width.ToString(CultureInfo.InvariantCulture))
            .Append('x').Append(placement.Footprint.Height.ToString(CultureInfo.InvariantCulture));
        return text.ToString();
    }

    /// <summary>
    /// The revision for one building: 1 when first observed, and +1 on the first read that sees a
    /// DIFFERENT attribute fingerprint. A read that observes no change returns the same int, so two
    /// reads around an attribute write differ and two reads of a quiet building do not.
    /// </summary>
    public int ObserveRevision(ulong networkId, string fingerprint)
    {
        lock (revisionGate)
        {
            if (buildingRevisions.TryGetValue(networkId, out var known))
            {
                if (string.Equals(known.Fingerprint, fingerprint, StringComparison.Ordinal))
                    return known.Value;

                known = new BuildingRevision(fingerprint, known.Value + 1);
                buildingRevisions[networkId] = known;
                return known.Value;
            }

            var initial = new BuildingRevision(fingerprint, 1);
            buildingRevisions[networkId] = initial;
            return initial.Value;
        }
    }

    public int CountUnplacedBuildings()
    {
        if (world is null)
            return 0;

        var count = 0;
        var propertyQuery = new QueryDescription().WithAll<Property>().WithNone<Placement>();
        world.Query(in propertyQuery, (ref Property _) => count++);
        var officeQuery = new QueryDescription().WithAll<Office>().WithNone<Placement>();
        world.Query(in officeQuery, (ref Office _) => count++);
        var schoolQuery = new QueryDescription().WithAll<School>().WithNone<Placement>();
        world.Query(in schoolQuery, (ref School _) => count++);
        return count;
    }
}
