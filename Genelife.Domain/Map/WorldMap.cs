using Arch.Core;
using Genelife.Components.Gen;
using Genelife.Components.Map;
using Genelife.Map.Store.Commands;

namespace Genelife.Map;

/// <summary>
/// Derived static map index. It mirrors <see cref="Placement"/> components,
/// owns occupancy and lot reservations, and can be rebuilt from the world.
/// It is never serialized as authoritative state.
/// </summary>
public sealed class WorldMap : IOccupancyLayer
{
    private readonly Dictionary<NetworkId, Placement> placements = new();
    private readonly Dictionary<TileCoord, NetworkId> occupiedBy = new();
    private readonly Dictionary<LotId, MapLot> lots = new();
    private readonly HashSet<TileCoord> reserved = new();

    /// <summary>Lots in generator id order, with the contiguous id ranges each zone occupies.</summary>
    private IReadOnlyList<MapLot> lotsById = Array.Empty<MapLot>();
    private readonly List<(MapZone Zone, int Start, int Count)> lotZoneRanges = new();

    /// <summary>Where a lot id sits in <see cref="lotsById"/> (the generator's own order).</summary>
    private readonly Dictionary<LotId, int> lotIndexById = new();

    /// <summary>
    /// The first index of <see cref="lotsById"/> in each zone that may still be placeable — the
    /// placement cursor. <see cref="TryChooseAnchor"/> used to restart at the beginning of the
    /// zone on every placement, so building N of a town re-walked the lots buildings 1..N-1 had
    /// already filled: at the product extent (16 000², ~4.4e5 lots) that is a lot-scan per
    /// placement for nothing. The cursor only ever advances past a lot that is <b>fully</b>
    /// occupied (see <see cref="AdvanceCursorPast"/>), because a lot with a single free tile can
    /// still take a smaller footprint — skipping it would change the world. Anything that frees
    /// a tile moves the cursor back (<see cref="RewindCursorFor"/>), so the invariant is
    /// "no lot before the cursor can be placed on", never "no lot before the cursor is empty".
    /// </summary>
    private readonly Dictionary<MapZone, int> firstOpenIndexByZone = new();

    /// <summary>The lot each placed building occupies, so freeing its tiles can rewind the cursor in O(1).</summary>
    private readonly Dictionary<NetworkId, LotId> placementLots = new();

    /// <summary>Distinct lot column <c>MinX</c> values, ascending — the first half of the lot lookup.</summary>
    private int[] lotColumns = Array.Empty<int>();

    /// <summary>Lot indices per column <c>MinX</c>, ascending by <c>MinY</c> — the second half.</summary>
    private readonly Dictionary<int, int[]> lotsByColumn = new();

    /// <summary>Whether the lots are one uniform lattice, so <see cref="FindLotContaining"/> answers exactly.</summary>
    private bool lotLatticeUniform;

    /// <summary>
    /// Lots that have a road tile anywhere on their own perimeter. A lot with none can never
    /// satisfy <c>HasRoadAccess</c>, so <see cref="TryChooseAnchor"/> and
    /// <see cref="FindAvailableLot"/> skip it in O(1) instead of reading the ~200 footprint
    /// tiles first. The pipeline world gives few lots frontage (its roads are
    /// settlement-confined), so without this pre-filter a product-extent population generation
    /// scans every lot of the zone and reads its footprint — measured 344 s for 5 000 genoses
    /// versus 5 s when the first candidate fits.
    /// </summary>
    private readonly HashSet<LotId> frontageLots = new();

    public MapOptions Options { get; private set; } = MapOptions.Default;
    public GeneratedMap? Layout { get; private set; }
    public int Version { get; private set; } = 1;

    public IReadOnlyDictionary<NetworkId, Placement> Placements => placements;
    public IReadOnlyCollection<MapLot> Lots => lots.Values;
    public int OccupiedTileCount => occupiedBy.Count;

    public int ReservedTileCount => reserved.Count;

    public void Load(GeneratedMap layout, int version)
    {
        Layout = layout;
        Options = layout.Options;
        Version = Math.Max(1, version);
        placements.Clear();
        occupiedBy.Clear();
        reserved.Clear();
        lots.Clear();
        lotIndexById.Clear();
        placementLots.Clear();
        firstOpenIndexByZone.Clear();

        // Precompute the lots that can have road frontage at all (see frontageLots). The
        // pipeline world answers this from its road model (no tile reads, so a product-extent
        // world costs O(lots) rectangle checks); the legacy world reads the cheap perimeter of
        // its small lattice worlds.
        frontageLots.Clear();
        var pipelineRoads = layout.PipelineRoads;
        foreach (var lot in layout.Lots)
        {
            var canHaveFrontage = pipelineRoads is not null
                ? pipelineRoads.AnyRoadIn(ExpandByOne(lot.Bounds))
                : HasPerimeterRoad(lot);
            if (canHaveFrontage)
                frontageLots.Add(lot.Id);
        }

        lotsById = layout.Lots;
        lotZoneRanges.Clear();
        for (var start = 0; start < lotsById.Count;)
        {
            var zone = lotsById[start].Zone;
            var end = start;
            while (end < lotsById.Count && lotsById[end].Zone == zone)
                end++;
            lotZoneRanges.Add((zone, start, end - start));
            start = end;
        }

        for (var index = 0; index < lotsById.Count; index++)
        {
            var lot = lotsById[index];
            lots[lot.Id] = lot;
            lotIndexById[lot.Id] = index;
        }

        BuildLotColumns();
    }

    /// <summary>
    /// Lots in the historical placement order: preferred zone first, then
    /// <see cref="MapZone.Mixed"/>, then every other zone — ties broken by
    /// <see cref="LotId"/> ascending. The old implementation materialised and
    /// sorted the whole lot list (<c>Where(...).OrderBy(...).ThenBy(...)</c>),
    /// which is <c>O(lots log lots)</c> per candidate: hundreds of thousands of
    /// lots per placement meant 57 placements took ~14 s of a world create.
    /// <see cref="MapGenerator"/> assigns zones in id order, so a zone is a
    /// contiguous id range and the identical order is enumerated from those ranges
    /// in <c>O(1)</c> setup and lazily thereafter.
    /// </summary>
    private IEnumerable<MapLot> LotsInPlacementOrder(MapZone preferred)
    {
        foreach (var (zone, start, count) in lotZoneRanges)
        {
            if (zone != preferred)
                continue;
            for (var i = FirstOpenIndex(zone, start); i < start + count; i++)
                yield return lotsById[i];
        }

        foreach (var (zone, start, count) in lotZoneRanges)
        {
            if (zone != MapZone.Mixed || zone == preferred)
                continue;
            for (var i = FirstOpenIndex(zone, start); i < start + count; i++)
                yield return lotsById[i];
        }

        foreach (var (zone, start, count) in lotZoneRanges)
        {
            if (zone == preferred || zone == MapZone.Mixed)
                continue;
            for (var i = FirstOpenIndex(zone, start); i < start + count; i++)
                yield return lotsById[i];
        }
    }

    /// <summary>The index this zone's enumeration starts at: its own start, or the placement cursor past it.</summary>
    private int FirstOpenIndex(MapZone zone, int zoneStart) =>
        firstOpenIndexByZone.TryGetValue(zone, out var cursor) && cursor > zoneStart ? cursor : zoneStart;

    /// <summary>
    /// Moves the zone's placement cursor past <paramref name="lot"/> — only valid when every tile
    /// of the lot is occupied, because then no footprint can ever fit it again. A lot with one free
    /// tile is left in front of the cursor: a smaller building could still use it.
    /// </summary>
    private void AdvanceCursorPast(MapLot lot)
    {
        if (!lotIndexById.TryGetValue(lot.Id, out var index))
            return;
        if (index + 1 > FirstOpenIndex(lot.Zone, index))
            firstOpenIndexByZone[lot.Zone] = index + 1;
    }

    /// <summary>Moves the zone's placement cursor back to <paramref name="lot"/> because a tile of it is free again.</summary>
    private void RewindCursorFor(MapLot lot)
    {
        if (!lotIndexById.TryGetValue(lot.Id, out var index))
            return;
        if (!firstOpenIndexByZone.TryGetValue(lot.Zone, out var cursor) || index < cursor)
            firstOpenIndexByZone[lot.Zone] = index;
    }

    /// <summary>
    /// Rewinds every zone's cursor to the start. Used when the map cannot name the lot a freed
    /// building sat in (a placement restored from a snapshot carries no lot id), so the safe
    /// answer is "nothing is known to be full".
    /// </summary>
    private void RewindAllCursors() => firstOpenIndexByZone.Clear();

    /// <summary>Whether every tile of the lot is occupied by a building, and so no footprint can fit it.</summary>
    private bool IsFullyOccupied(MapLot lot)
    {
        foreach (var tile in Enumerate(lot.Bounds))
        {
            if (!occupiedBy.ContainsKey(tile))
                return false;
        }

        return true;
    }

    public void ResetGeneration(GeneratedMap layout)
    {
        Load(layout, 1);
    }

    public bool IsInBounds(TileCoord tile) => Options.Bounds.Contains(tile);

    public bool IsWalkable(TileCoord tile)
    {
        if (!IsInBounds(tile))
            return false;

        var flags = FlagsAt(tile);
        return (flags & (TileFlags.Land | TileFlags.Road)) != 0
            && (flags & (TileFlags.Water | TileFlags.Occupied | TileFlags.Reserved)) == 0;
    }

    public bool IsRoad(TileCoord tile) =>
        IsInBounds(tile) && (FlagsAt(tile) & TileFlags.Road) != 0;

    /// <summary>
    /// The flags of a tile: base terrain comes from the world's dense <see cref="GeneratedMap.Tiles"/>
    /// plane (ticket 0006 — generated once at creation, read by index), while
    /// <see cref="TileFlags.Occupied"/> and <see cref="TileFlags.Reserved"/> are sparse overlays tracked by
    /// this map. The occupancy/reservation layers store nothing per tile; the terrain plane is the one
    /// world-sized array, and it is the generator's, not this map's.
    /// </summary>
    public TileFlags FlagsAt(TileCoord tile)
    {
        if (!IsInBounds(tile))
            return TileFlags.None;

        var flags = Layout?.FlagsAt(tile) ?? TileFlags.None;
        if (occupiedBy.ContainsKey(tile))
            flags |= TileFlags.Occupied;
        if (reserved.Contains(tile))
            flags |= TileFlags.Reserved;
        return flags;
    }

    public bool TryGetPlacement(NetworkId id, out Placement placement) =>
        placements.TryGetValue(id, out placement);

    public NetworkId BuildingAt(TileCoord tile) =>
        occupiedBy.TryGetValue(tile, out var id) ? id : default;

    /// <summary>
    /// The first tile of <paramref name="rect"/> a building footprint owns, if any
    /// (<see cref="IOccupancyLayer.TryFindOccupiedTile"/>). The index is sparse, so this costs
    /// O(occupied tiles) and never scans the rectangle.
    /// </summary>
    public bool TryFindOccupiedTile(MapBounds rect, out TileCoord tile)
    {
        foreach (var pair in occupiedBy)
        {
            if (!rect.Contains(pair.Key))
                continue;

            tile = pair.Key;
            return true;
        }

        tile = default;
        return false;
    }

    public IEnumerable<NetworkId> BuildingsInBounds(MapBounds bounds)
    {
        foreach (var pair in placements)
        {
            if (pair.Value.Bounds.Intersects(bounds))
                yield return pair.Key;
        }
    }

    public PlacementError CanPlace(
        BuildingKind kind,
        Footprint footprint,
        TileCoord anchor,
        string district,
        out MapLot? lot,
        out string? message,
        MapLot? knownLot = null)
    {
        lot = null;
        message = null;

        if (!footprint.IsValid)
        {
            message = "Footprint must be positive.";
            return PlacementError.InvalidFootprint;
        }

        var bounds = MapBounds.FromAnchor(anchor, footprint);
        if (!Options.Bounds.Contains(bounds))
        {
            message = $"Footprint {bounds} is outside {Options.Bounds}.";
            return PlacementError.OutOfBounds;
        }

        var preferredZone = ZoneFor(kind);
        // A caller that already walked the lot list (TryChooseAnchor /
        // FindAvailableLot) passes the lot it is testing: re-deriving it here
        // would scan every lot in the world once per candidate.
        lot = knownLot is { } known && known.Bounds.Contains(bounds)
            ? known
            : FindLot(bounds, preferredZone);
        if (lot is null)
        {
            message = $"No {preferredZone} lot can fit {footprint} at {anchor}.";
            return PlacementError.NoAvailableLot;
        }

        if (lot.Zone != preferredZone && lot.Zone != MapZone.Mixed)
        {
            message = $"Lot {lot.Id} is zoned {lot.Zone}, not {preferredZone}.";
            return PlacementError.WrongZone;
        }

        if (lot.IsReserved && lot.ReservedBy != default)
        {
            message = $"Lot {lot.Id} is reserved by building {lot.ReservedBy}.";
            return PlacementError.LotReserved;
        }

        foreach (var tile in footprint.Tiles(anchor))
        {
            var flags = FlagsAt(tile);
            if ((flags & (TileFlags.Water | TileFlags.Occupied)) != 0)
            {
                message = $"Tile {tile} is already blocked.";
                return PlacementError.Occupied;
            }
        }

        if (!HasRoadAccess(footprint, anchor))
        {
            message = "Building has no adjacent road access.";
            return PlacementError.NoRoadAccess;
        }

        return PlacementError.None;
    }

    public Placement Place(
        NetworkId id,
        BuildingKind kind,
        Footprint footprint,
        TileCoord anchor,
        TileCoord entry,
        LotId? lotId = null)
    {
        if (placements.ContainsKey(id))
            throw new InvalidOperationException($"Building {id.Value} already has a placement.");

        var placement = new Placement(anchor, footprint, entry, kind);
        AddPlacement(id, placement);
        if (lotId is { } lotKey)
        {
            placementLots[id] = lotKey;
            ReleaseLot(lotKey);

            // The placement cursor may only skip a lot it can never be asked for again, so the
            // check is the strong one: every tile of the lot occupied, not merely "the lot has
            // been used once".
            if (lots.TryGetValue(lotKey, out var placedLot) && IsFullyOccupied(placedLot))
                AdvanceCursorPast(placedLot);
        }

        Version++;
        return placement;
    }

    /// <summary>
    /// Validates a move for an already placed building. Tiles already occupied by
    /// the building are ignored so a building can move within or over its own
    /// footprint without a transient double-reservation.
    /// </summary>
    public PlacementError CanRelocate(
        NetworkId id,
        TileCoord anchor,
        TileCoord entry,
        out MapLot? lot,
        out string? message)
    {
        lot = null;
        message = null;

        if (!placements.TryGetValue(id, out var current))
        {
            message = $"Building {id.Value} has no placement.";
            return PlacementError.DuplicateNetworkId;
        }

        var footprint = current.Footprint;
        var kind = current.Kind;
        var bounds = MapBounds.FromAnchor(anchor, footprint);
        if (!Options.Bounds.Contains(bounds))
        {
            message = $"Footprint {bounds} is outside {Options.Bounds}.";
            return PlacementError.OutOfBounds;
        }

        var preferredZone = ZoneFor(kind);
        lot = FindLot(bounds, preferredZone);
        if (lot is null)
        {
            message = $"No {preferredZone} lot can fit {footprint} at {anchor}.";
            return PlacementError.NoAvailableLot;
        }

        var reservedBySelf = lot.IsReserved && lot.ReservedBy == id.Value;
        if (lot.IsReserved && lot.ReservedBy != default && !reservedBySelf)
        {
            message = $"Lot {lot.Id} is reserved by building {lot.ReservedBy}.";
            return PlacementError.LotReserved;
        }

        var blockedFlags = reservedBySelf ? TileFlags.Water : TileFlags.Water | TileFlags.Reserved;
        foreach (var tile in footprint.Tiles(anchor))
        {
            if (occupiedBy.TryGetValue(tile, out var owner) && owner != id)
            {
                message = $"Tile {tile} is occupied by building {owner.Value}.";
                return PlacementError.Occupied;
            }

            var flags = FlagsAt(tile);
            if ((flags & blockedFlags) != 0)
            {
                message = $"Tile {tile} is blocked.";
                return PlacementError.Occupied;
            }
        }

        if (!HasRoadAccess(footprint, anchor))
        {
            message = "Building has no adjacent road access.";
            return PlacementError.NoRoadAccess;
        }

        if (footprint.Tiles(anchor).Contains(entry))
        {
            message = "Entry must be outside the destination footprint.";
            return PlacementError.EntryBlocked;
        }

        var entryIsOwnTile = occupiedBy.TryGetValue(entry, out var entryOwner) && entryOwner == id;
        var entryBlockedByTerrain = (FlagsAt(entry) & (TileFlags.Water | TileFlags.Reserved)) != 0;
        if (entryBlockedByTerrain || (!entryIsOwnTile && !IsWalkable(entry)))
        {
            message = $"Entry {entry} is not walkable.";
            return PlacementError.EntryBlocked;
        }

        return PlacementError.None;
    }

    /// <summary>
    /// Applies a relocation that already passed <see cref="CanRelocate"/>.
    /// Occupancy moves atomically and the map version advances.
    /// </summary>
    public Placement Relocate(NetworkId id, TileCoord anchor, TileCoord entry)
    {
        if (!placements.TryGetValue(id, out var current))
            throw new InvalidOperationException($"Building {id.Value} has no placement.");

        RemoveInternal(id);
        var placement = new Placement(anchor, current.Footprint, entry, current.Kind, current.Rotation);
        AddPlacement(id, placement);
        ReleaseLotReservedBy(id, current.Bounds, current.Kind);
        ReleaseLotReservedBy(id, placement.Bounds, placement.Kind);
        Version++;
        return placement;
    }

    private void ReleaseLotReservedBy(NetworkId id, MapBounds bounds, BuildingKind kind)
    {
        var lot = FindLot(bounds, ZoneFor(kind));
        if (lot is { IsReserved: true } && lot.ReservedBy == id.Value)
            ReleaseLot(lot.Id);
    }

    public void RestorePlacement(NetworkId id, Placement placement)
    {
        AddPlacement(id, placement);
    }

    public bool Remove(NetworkId id)
    {
        if (!placements.Remove(id, out var placement))
            return false;

        foreach (var tile in placement.Tiles())
            occupiedBy.Remove(tile);

        RewindCursorForFreed(id);
        Version++;
        return true;
    }

    public bool TryReserveLot(LotId lotId, NetworkId buildingId, out MapLot? lot)
    {
        lot = null;
        if (!lots.TryGetValue(lotId, out var found) || found.IsReserved)
            return false;

        lot = found;
        found.IsReserved = true;
        found.ReservedBy = buildingId.Value;
        foreach (var tile in Enumerate(found.Bounds))
            SetReserved(tile, true);
        return true;
    }

    public void ReleaseLot(LotId lotId)
    {
        if (!lots.TryGetValue(lotId, out var lot))
            return;

        lot.IsReserved = false;
        lot.ReservedBy = null;
        foreach (var tile in Enumerate(lot.Bounds))
        {
            if (!occupiedBy.ContainsKey(tile))
                SetReserved(tile, false);
        }

        // Releasing a reservation frees the lot's tiles, so the placement cursor may no longer
        // skip it.
        RewindCursorFor(lot);
    }

    public MapLot? FindAvailableLot(BuildingKind kind, Footprint footprint)
    {
        var preferred = ZoneFor(kind);
        foreach (var lot in LotsInPlacementOrder(preferred))
        {
            if (lot.IsReserved || !lot.CanFit(footprint) || !frontageLots.Contains(lot.Id))
                continue;

            if (TryLotAnchors(lot, kind, footprint, string.Empty, out _, out _, out _))
                return lot;
        }

        return null;
    }

    public PlacementError TryChooseAnchor(
        BuildingKind kind,
        Footprint footprint,
        string district,
        out TileCoord anchor,
        out MapLot? lot,
        out string? message)
    {
        var preferred = ZoneFor(kind);
        foreach (var candidate in LotsInPlacementOrder(preferred))
        {
            if (candidate.IsReserved || !candidate.CanFit(footprint) || !frontageLots.Contains(candidate.Id))
                continue;

            if (TryLotAnchors(candidate, kind, footprint, district, out var candidateAnchor, out var placedLot, out var candidateMessage))
            {
                anchor = candidateAnchor;
                lot = placedLot;
                message = candidateMessage;
                return PlacementError.None;
            }
        }

        anchor = default;
        lot = null;
        message = $"No available lot can fit {footprint} for {kind}.";
        return PlacementError.NoAvailableLot;
    }

    /// <summary>
    /// Tries the four corners of a lot for a footprint. The pipeline's road network is not a
    /// uniform lattice, so a lot may have road access on only one edge; a single top-left
    /// anchor would reject a lot whose road is on its bottom or right edge. The four corners
    /// keep the same lot/zone contract while letting the footprint meet the road.
    /// </summary>
    private bool TryLotAnchors(
        MapLot lot,
        BuildingKind kind,
        Footprint footprint,
        string district,
        out TileCoord anchor,
        out MapLot? placedLot,
        out string? message)
    {
        var left = lot.Bounds.MinX;
        var top = lot.Bounds.MinY;
        var right = lot.Bounds.MaxX - footprint.Width + 1;
        var bottom = lot.Bounds.MaxY - footprint.Height + 1;

        var candidates = new[]
        {
            new TileCoord(left, top),
            new TileCoord(right, top),
            new TileCoord(left, bottom),
            new TileCoord(right, bottom)
        };

        for (var i = 0; i < candidates.Length; i++)
        {
            var candidate = candidates[i];
            if (i > 0 && candidate == candidates[0])
                continue;
            var error = CanPlace(kind, footprint, candidate, district, out placedLot, out message, lot);
            if (error == PlacementError.None)
            {
                anchor = candidate;
                return true;
            }
        }

        anchor = default;
        placedLot = null;
        message = null;
        return false;
    }

    public List<PlacementIssue> Reconcile(World world)
    {
        var issues = new List<PlacementIssue>();
        var seen = new HashSet<NetworkId>();
        var occupied = new Dictionary<TileCoord, NetworkId>();
        var query = new QueryDescription().WithAll<Placement, NetworkId>();
        world.Query(in query, (Entity entity, ref Placement placement, ref NetworkId id) =>
        {
            if (!seen.Add(id))
                issues.Add(new PlacementIssue(id.Value, "DuplicateNetworkId", "Multiple placements share a network id.", placement.Anchor));

            if (!Options.Bounds.Contains(placement.Bounds))
                issues.Add(new PlacementIssue(id.Value, "OutOfBounds", "Placement lies outside map bounds.", placement.Anchor));

            foreach (var tile in placement.Tiles())
            {
                if (occupied.TryGetValue(tile, out var other))
                    issues.Add(new PlacementIssue(id.Value, "Overlap", $"Tile {tile} is also occupied by {other.Value}.", tile));
                else
                    occupied[tile] = id;
            }
        });
        return issues;
    }

    public void Rebuild(World world)
    {
        foreach (var id in placements.Keys.ToList())
            RemoveInternal(id);

        placements.Clear();
        occupiedBy.Clear();
        placementLots.Clear();
        RewindAllCursors();
        foreach (var lot in lots.Values)
        {
            lot.IsReserved = false;
            lot.ReservedBy = null;
        }

        reserved.Clear();

        var query = new QueryDescription().WithAll<Placement, NetworkId>();
        world.Query(in query, (ref Placement placement, ref NetworkId id) =>
        {
            AddPlacement(id, placement);
        });
    }

    private void AddPlacement(NetworkId id, Placement placement)
    {
        placements[id] = placement;
        foreach (var tile in placement.Tiles())
        {
            occupiedBy[tile] = id;
            SetReserved(tile, false);
        }
    }

    private void RemoveInternal(NetworkId id)
    {
        if (!placements.TryGetValue(id, out var placement))
            return;

        foreach (var tile in placement.Tiles())
            occupiedBy.Remove(tile);

        RewindCursorForFreed(id);
    }

    /// <summary>
    /// Moves the placement cursor back for a building whose tiles were just freed. A building
    /// restored from a snapshot carries no lot id (nothing to name), so the conservative answer
    /// is to forget every cursor: a cursor that is too low only costs a few lot reads, a cursor
    /// that is too high would silently skip a placeable lot and change the world.
    /// </summary>
    private void RewindCursorForFreed(NetworkId id)
    {
        if (!placementLots.Remove(id, out var lotId))
        {
            RewindAllCursors();
            return;
        }

        if (lots.TryGetValue(lotId, out var lot))
            RewindCursorFor(lot);
    }

    /// <summary>
    /// Sets or clears the sparse <see cref="TileFlags.Reserved"/> overlay on a tile.
    /// Out-of-bounds tiles are ignored, matching the historical dense-flag guard.
    /// </summary>
    private void SetReserved(TileCoord tile, bool enabled)
    {
        if (!IsInBounds(tile))
            return;

        if (enabled)
            reserved.Add(tile);
        else
            reserved.Remove(tile);
    }

    /// <summary>
    /// Whether the lot has a road tile anywhere on its own perimeter — the union of the tiles
    /// <see cref="HasRoadAccess"/> examines at the lot's four corner anchors. A lot without one
    /// can never be placed on, so <see cref="frontageLots"/> removes it up front. Used for the
    /// legacy lattice world (below the product extent), whose tile reads are cheap.
    /// </summary>
    private bool HasPerimeterRoad(MapLot lot)
    {
        var bounds = lot.Bounds;
        for (var x = bounds.MinX - 1; x <= bounds.MaxX + 1; x++)
        {
            if (IsRoad(new TileCoord(x, bounds.MinY - 1)) || IsRoad(new TileCoord(x, bounds.MaxY + 1)))
                return true;
        }

        for (var y = bounds.MinY - 1; y <= bounds.MaxY + 1; y++)
        {
            if (IsRoad(new TileCoord(bounds.MinX - 1, y)) || IsRoad(new TileCoord(bounds.MaxX + 1, y)))
                return true;
        }

        return false;
    }

    private static MapBounds ExpandByOne(MapBounds bounds) =>
        new(bounds.MinX - 1, bounds.MinY - 1, bounds.MaxX + 1, bounds.MaxY + 1);

    private bool HasRoadAccess(Footprint footprint, TileCoord anchor)
    {
        for (var x = -1; x <= footprint.Width; x++)
        {
            if (IsRoad(new TileCoord(anchor.X + x, anchor.Y - 1)) ||
                IsRoad(new TileCoord(anchor.X + x, anchor.Y + footprint.Height)))
                return true;
        }

        for (var y = -1; y <= footprint.Height; y++)
        {
            if (IsRoad(new TileCoord(anchor.X - 1, anchor.Y + y)) ||
                IsRoad(new TileCoord(anchor.X + footprint.Width, anchor.Y + y)))
                return true;
        }

        return false;
    }

    public TileCoord ChooseEntry(Footprint footprint, TileCoord anchor)
    {
        var candidates = new List<TileCoord>();
        for (var x = -1; x <= footprint.Width; x++)
        {
            candidates.Add(new TileCoord(anchor.X + x, anchor.Y - 1));
            candidates.Add(new TileCoord(anchor.X + x, anchor.Y + footprint.Height));
        }
        for (var y = -1; y <= footprint.Height; y++)
        {
            candidates.Add(new TileCoord(anchor.X - 1, anchor.Y + y));
            candidates.Add(new TileCoord(anchor.X + footprint.Width, anchor.Y + y));
        }

        foreach (var tile in candidates.OrderBy(candidate => IsRoad(candidate) ? 0 : 1).ThenBy(candidate => candidate.Y).ThenBy(candidate => candidate.X))
        {
            if (IsWalkable(tile))
                return tile;
        }

        return anchor;
    }

    /// <summary>
    /// The lot containing <paramref name="bounds"/> whose zone the building may use, or null.
    ///
    /// <para><b>Why this is not a scan any more.</b> Lots do not overlap, so "the lot containing
    /// this rectangle" is one answer, not a search — but the implementation was
    /// <c>lots.Values.Where(...).OrderBy(...).FirstOrDefault()</c>, an O(lots) walk plus a sort on
    /// every call. <see cref="CanPlace"/> calls it whenever the caller has no lot in hand, and
    /// <c>BuildingPlacementService.TryPlaceNear</c> calls <see cref="CanPlace"/> once per tile in
    /// a 64-tile ring search (GLF-83 sites offices near a home anchor): at the product extent
    /// (16 000², ~4.4e5 lots) that is a lot-scan per candidate tile, and it was the dominant cost
    /// of a cold population generation.</para>
    ///
    /// <para>Lots are the generator's lattice, so the containing lot is found by two binary
    /// searches: the column whose <c>MinX</c> is the greatest one at or below the rectangle's, then
    /// the row in it by <c>MinY</c>. The answer is identical — the same unique lot — and the scan is
    /// kept only for a layout whose lots are not one uniform lattice (a legacy or synthetic map),
    /// where the column assumption does not hold.</para>
    /// </summary>
    private MapLot? FindLot(MapBounds bounds, MapZone preferred)
    {
        var lot = FindLotContaining(bounds);
        if (lot is null)
            return null;

        return lot.Zone == preferred || lot.Zone == MapZone.Mixed ? lot : null;
    }

    private MapLot? FindLotContaining(MapBounds bounds)
    {
        if (!lotLatticeUniform)
            return FindLotByScan(bounds);

        var column = GreatestAtOrBelow(lotColumns, bounds.MinX);
        if (column < 0)
            return null;

        var rows = lotsByColumn[lotColumns[column]];
        var row = GreatestLotAtOrBelow(rows, bounds.MinY);
        if (row < 0)
            return null;

        var lot = lotsById[rows[row]];
        return lot.Bounds.Contains(bounds) ? lot : null;
    }

    private MapLot? FindLotByScan(MapBounds bounds) =>
        lots.Values
            .Where(lot => lot.Bounds.Contains(bounds))
            .OrderBy(lot => lot.Id.Value)
            .FirstOrDefault();

    /// <summary>The index of the greatest entry of a sorted array at or below <paramref name="value"/>, or -1.</summary>
    private static int GreatestAtOrBelow(int[] sorted, int value)
    {
        var low = 0;
        var high = sorted.Length - 1;
        var found = -1;
        while (low <= high)
        {
            var mid = low + (high - low) / 2;
            if (sorted[mid] <= value)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return found;
    }

    /// <summary>The position in a column of the greatest lot whose <c>MinY</c> is at or below the value, or -1.</summary>
    private int GreatestLotAtOrBelow(int[] lotIndices, int value)
    {
        var low = 0;
        var high = lotIndices.Length - 1;
        var found = -1;
        while (low <= high)
        {
            var mid = low + (high - low) / 2;
            if (lotsById[lotIndices[mid]].Bounds.MinY <= value)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return found;
    }

    /// <summary>
    /// Builds the column index <see cref="FindLotContaining"/> searches, and decides whether the
    /// lots are one uniform lattice (the generator's) or something the column search cannot answer
    /// for.
    /// </summary>
    private void BuildLotColumns()
    {
        lotColumns = Array.Empty<int>();
        lotsByColumn.Clear();
        lotLatticeUniform = false;
        if (lotsById.Count == 0)
            return;

        var width = lotsById[0].Bounds.Width;
        var height = lotsById[0].Bounds.Height;
        var byColumn = new Dictionary<int, List<int>>();
        foreach (var lot in lotsById)
        {
            if (lot.Bounds.Width != width || lot.Bounds.Height != height)
                return; // not one uniform lattice: FindLot keeps the scan

            if (!byColumn.TryGetValue(lot.Bounds.MinX, out var column))
            {
                column = new List<int>();
                byColumn[lot.Bounds.MinX] = column;
            }

            column.Add(lotIndexById[lot.Id]);
        }

        var columns = new int[byColumn.Count];
        var c = 0;
        foreach (var (minX, indices) in byColumn)
        {
            // The generator emits lots row by row within a column, so the indices are already in
            // MinY order; sorting keeps this correct for any other producer.
            if (!IsAscendingByMinY(indices))
                indices.Sort((a, b) => lotsById[a].Bounds.MinY.CompareTo(lotsById[b].Bounds.MinY));
            lotsByColumn[minX] = indices.ToArray();
            columns[c++] = minX;
        }

        Array.Sort(columns);

        // The lookup answers "which column can contain this x" from "the greatest column at or
        // below x", which is only exact when no two columns share an x — otherwise a staggered
        // layout could hide the containing lot in the column before the one found.
        for (var i = 1; i < columns.Length; i++)
        {
            if (columns[i - 1] + width > columns[i])
                return;
        }

        lotColumns = columns;
        lotLatticeUniform = true;
    }

    private bool IsAscendingByMinY(List<int> indices)
    {
        for (var i = 1; i < indices.Count; i++)
        {
            if (lotsById[indices[i]].Bounds.MinY < lotsById[indices[i - 1]].Bounds.MinY)
                return false;
        }

        return true;
    }

    public static MapZone ZoneFor(BuildingKind kind) => kind switch
    {
        BuildingKind.Residential => MapZone.Residential,
        BuildingKind.Office => MapZone.Commercial,
        BuildingKind.School => MapZone.Education,
        BuildingKind.Civic => MapZone.Civic,
        _ => MapZone.Mixed
    };

    private static IEnumerable<TileCoord> Enumerate(MapBounds bounds)
    {
        for (var y = bounds.MinY; y <= bounds.MaxY; y++)
        {
            for (var x = bounds.MinX; x <= bounds.MaxX; x++)
                yield return new TileCoord(x, y);
        }
    }
}
