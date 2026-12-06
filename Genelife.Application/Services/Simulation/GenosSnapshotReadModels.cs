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
/// The per-tick snapshot rows: the genos and company rows the world snapshot
/// carries, and the published position rows that serve the agents' draw without
/// taking the world lock.
/// <para>
/// Assumes the caller holds the engine lock: every member is invoked from a
/// <c>SimulationEngine</c> lock scope, and this class never takes the lock itself.
/// </para>
/// </summary>
internal sealed class GenosSnapshotReadModels
{
    private readonly SimulationEngine engine;

    public GenosSnapshotReadModels(SimulationEngine engine) => this.engine = engine;

    // The agents' draw read, published with each snapshot as an immutable copy so a request never
    // takes the world lock (t_7a31c312).
    private PublishedPositions? publishedPositions;

    // Appearance is a pure function of traits, age band and version; the snapshot build is the only
    // writer, and it runs under the world lock or the snapshot consumer's read lock.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Entity, AppearanceCacheEntry> appearanceCache = new();

    /// <summary>
    /// One agent's draw position as published with a snapshot. The tile is kept beside the
    /// float position because the request-side rect filter is in TILE coordinates while the
    /// client draws the float one; a missing <see cref="TilePosition"/> is carried as
    /// <see cref="HasTile"/> = false rather than as a fabricated (0,0) tile.
    /// </summary>
    internal readonly record struct PublishedPosition(
        ulong NetworkId,
        float X,
        float Y,
        bool HasTile,
        int TileX,
        int TileY);

    /// <summary>The whole-population draw read published with one snapshot.</summary>
    internal sealed record PublishedPositions(long AsOfTick, IReadOnlyList<PublishedPosition> Rows);

    private readonly record struct AppearanceCacheEntry(
        Traits Traits,
        AgeBand Band,
        byte Version,
        ulong StableKey,
        AppearanceDto Dto);

    private World? world => engine.WorldUnlocked;
    private long tick => engine.TickUnlocked;
    private EmploymentIndex? employmentIndex => engine.EmploymentIndexUnlocked;
    private NetworkIdRegistry networkIds => engine.NetworkIdsUnlocked;
    private static string[] ActionNames => SimulationEngine.ActionNamesArray;
    private ulong? PlacedBuildingNetworkId(World world, Entity building) => engine.PlacedBuildingNetworkIdOf(world, building);

    private static ulong GetNetworkId(World world, Entity entity) => SimulationEngine.GetNetworkId(world, entity);

    /// <summary>The published draw read, or null when the publish path failed.</summary>
    public PublishedPositions? Published => Volatile.Read(ref publishedPositions);

    /// <summary>Publishes the draw read for this tick; a failure clears it (see PublishSnapshot).</summary>
    public void PublishPositions(World world, long asOfTick) =>
        Volatile.Write(ref publishedPositions, CollectPositions(world, asOfTick));

    public void ClearPublishedPositions() => Volatile.Write(ref publishedPositions, null);

    public void ClearAppearanceCache() => appearanceCache.Clear();

    public List<GenosStatus> BuildGenosSnapshots(World world)
    {
        var genoses = new List<GenosStatus>();
        var query = new QueryDescription().WithAll<GenName, Needs, CurrentAction>();

        world.Query(in query, (Entity entity, ref GenName name, ref Needs needs, ref CurrentAction action) =>
        {
            var isPlayerControlled = world.Has<PlayerControlled>(entity);
            var status = new GenosStatus
            {
                NetworkId = world.Has<NetworkId>(entity) ? world.Get<NetworkId>(entity).Value : 0,
                Name = name.Name,
                Age = world.TryGet<Alive>(entity, out var alive) ? alive.Age : 0,
                IsPlayerControlled = isPlayerControlled,
                Hunger = MathF.Round(needs.Hunger, 1),
                Energy = MathF.Round(needs.Energy, 1),
                Hygiene = MathF.Round(needs.Hygiene, 1),
                Bladder = MathF.Round(needs.Bladder, 1),
                CurrentAction = GetActionName(action.Type),
                TimeRemaining = MathF.Round(action.TimeRemaining, 2)
            };

            status.Appearance = GetCachedAppearance(world, entity);

            if (world.Has<Location>(entity))
            {
                ref var location = ref world.Get<Location>(entity);
                status.X = MathF.Round(location.Position.X, 2);
                status.Y = MathF.Round(location.Position.Y, 2);
            }

            if (world.Has<TilePosition>(entity))
            {
                var tile = world.Get<TilePosition>(entity).Tile;
                status.TileX = tile.X;
                status.TileY = tile.Y;
            }

            if (world.Has<MoveTarget>(entity))
            {
                var target = world.Get<MoveTarget>(entity);
                status.HasMoveTarget = target.HasTarget;
                status.MoveTargetX = target.Tile.X;
                status.MoveTargetY = target.Tile.Y;
            }

            if (world.Has<Wallet>(entity))
                status.WalletBalance = world.Get<Wallet>(entity).Balance.Units;
            if (world.Has<SavingsAccount>(entity))
                status.SavingsBalance = world.Get<SavingsAccount>(entity).Balance.Units;
            if (world.Has<ConsumptionState>(entity))
                status.UnmetDemand = world.Get<ConsumptionState>(entity).UnmetDemand.Units;

            // Occupancy panel links: the office the genos works in (plus its position) and
            // the property its housing unit sits in (plus the unit number). The building ids
            // resolve through the network-id registry, so an unplaced, destroyed or
            // unregistered entity yields null (the client's "unknown") instead of a dangling
            // id. The string fields collapse empty values to null for the same reason.
            if (world.TryGet<Employee>(entity, out var employee))
            {
                status.WorkplaceBuildingNetworkId = PlacedBuildingNetworkId(world, employee.Office);
                status.JobPosition = Blank(employee.Position);
            }
            if (world.TryGet<Residence>(entity, out var residence) &&
                world.TryGet<HousingUnit>(residence.Unit, out var unit))
            {
                status.HousingBuildingNetworkId = PlacedBuildingNetworkId(world, unit.Property);
                status.HousingUnitNumber = Blank(unit.UnitNumber);
            }

            genoses.Add(status);
        });

        return genoses;
    }

    /// <summary>
    /// The whole-population scan. Must be called with the world held (the publish path holds
    /// the read lock, the fallback holds the write lock).
    /// </summary>
    public static PublishedPositions CollectPositions(World? world, long asOfTick)
    {
        var rows = new List<PublishedPosition>();
        if (world is not null)
        {
            var query = new QueryDescription().WithAll<GenName, Needs, CurrentAction, NetworkId>();
            world.Query(in query, (Entity entity, ref GenName name, ref Needs needs, ref CurrentAction action, ref NetworkId id) =>
            {
                // Never fabricate a draw position. Every genos-creation path (initial
                // population, immigration, admin add, restore) adds a Location, so a
                // missing component means the world's positions were lost — a
                // persistence/placement fault, not a valid (0,0). Serving the default
                // would make a broken world look like real data (t_9ee2f1ba).
                if (!world.TryGet<Location>(entity, out var location))
                {
                    throw new InvalidOperationException(
                        $"Genos {id.Value} has no Location; refusing to serve a fabricated (0,0) draw position. "
                        + "Agent positions are not loadable — this is a persistence fault, not valid data.");
                }

                var hasTile = world.TryGet<TilePosition>(entity, out var tilePosition);
                rows.Add(new PublishedPosition(
                    id.Value,
                    location.Position.X,
                    location.Position.Y,
                    hasTile,
                    hasTile ? tilePosition.Tile.X : 0,
                    hasTile ? tilePosition.Tile.Y : 0));
            });
        }

        return new PublishedPositions(asOfTick, rows);
    }

    /// <summary>
    /// Applies the optional tile rectangle to a published copy and stamps it. The payload is
    /// unchanged from the locked scan: <c>{ networkId, x, y }</c> per agent plus
    /// <c>asOfTick</c>.
    /// </summary>
    public static GenosPositionBatch ProjectPositions(
        PublishedPositions published,
        int? minX,
        int? minY,
        int? maxX,
        int? maxY)
    {
        var batch = new GenosPositionBatch { AsOfTick = published.AsOfTick };

        var filter = minX.HasValue && minY.HasValue && maxX.HasValue && maxY.HasValue;
        if (filter && (minX!.Value > maxX!.Value || minY!.Value > maxY!.Value))
        {
            throw new ArgumentOutOfRangeException(
                nameof(minX),
                $"The genos position rectangle ({minX},{minY})..({maxX},{maxY}) is inverted.");
        }

        foreach (var row in published.Rows)
        {
            if (filter)
            {
                if (!row.HasTile)
                    continue;
                if (row.TileX < minX!.Value || row.TileX > maxX!.Value ||
                    row.TileY < minY!.Value || row.TileY > maxY!.Value)
                    continue;
            }

            batch.Genoses.Add(new GenosPosition
            {
                NetworkId = row.NetworkId,
                X = row.X,
                Y = row.Y
            });
        }

        // The whole-population read is the diagnostic shape: a world where every
        // agent shares one position is degenerate (positions were never assigned),
        // which is exactly how a failed write/placement presents. Refuse it loudly
        // rather than hand a client a plausible array of (0,0)s. A rect read is not
        // checked here — two agents can legitimately share a tile inside a viewport.
        if (!filter && batch.Genoses.Count > 1
            && batch.Genoses.Select(p => (p.X, p.Y)).Distinct().Count() == 1)
        {
            throw new InvalidOperationException(
                $"All {batch.Genoses.Count} agents report the same draw position "
                + $"({batch.Genoses[0].X},{batch.Genoses[0].Y}); the agent layer's positions are degenerate. "
                + "Refusing to serve a plausible zero — this is a failed placement/persistence, not valid data.");
        }

        return batch;
    }

    private static string? Blank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>
    /// Derives a genos's appearance only when its inputs changed. The derivation
    /// depends on traits, age band, appearance version and the stable key
    /// (network id), so all four are part of the cache stamp.
    /// </summary>
    public AppearanceDto? GetCachedAppearance(World world, Entity entity)
    {
        if (!world.Has<Traits>(entity) || !world.Has<Alive>(entity))
            return null;

        var traits = world.Get<Traits>(entity);
        var age = world.Get<Alive>(entity).Age;
        var band = AgingAppearancePolicy.BandFor(age);
        var version = AppearanceDescriptor.CurrentVersion;
        var stableKey = AppearanceMapper.StableKey(world, entity);

        if (appearanceCache.TryGetValue(entity, out var cached) &&
            cached.Version == version &&
            cached.Band == band &&
            cached.StableKey == stableKey &&
            cached.Traits.Equals(traits))
        {
            return cached.Dto;
        }

        if (!AppearanceMapper.TryDerive(world, entity, out var descriptor, version))
            return null;

        var dto = AppearanceMapper.ToDto(descriptor);
        appearanceCache[entity] = new AppearanceCacheEntry(traits, band, version, stableKey, dto);
        return dto;
    }

    public static List<CompanyStatus> BuildCompanySnapshots(World world, EmploymentIndex index)
    {
        var companies = new List<CompanyStatus>();
        var query = new QueryDescription().WithAll<CompanyName>();

        // One office pass per snapshot keeps this O(companies + offices) instead
        // of running an Office query inside the company loop.
        var officesByCompany = CompanyOfficeCounter.CountOpenByCompany(world);

        world.Query(in query, (Entity entity, ref CompanyName companyName) =>
        {
            var status = new CompanyStatus
            {
                NetworkId = world.Has<NetworkId>(entity) ? world.Get<NetworkId>(entity).Value : 0,
                Name = companyName.Name,
                EmployeeCount = index.CountEmployees(entity),
                OfficeCount = officesByCompany.GetValueOrDefault(entity)
            };

            if (world.Has<CompanyAccount>(entity))
            {
                var financials = CompanyFinancialSnapshot.From(world.Get<CompanyAccount>(entity));
                status.Balance = financials.Balance;
                status.ReservedForPayroll = financials.ReservedForPayroll;
                status.Arrears = financials.Arrears;
                status.RevenueLastCycle = financials.RevenueLastCycle;
                status.WagesLastCycle = financials.WagesLastCycle;
                status.Solvency = financials.Solvency;
            }

            companies.Add(status);
        });

        return companies;
    }

    private static string GetActionName(ActionType action)
    {
        var index = (int)action;
        return (uint)index < (uint)ActionNames.Length ? ActionNames[index] : action.ToString();
    }
}
