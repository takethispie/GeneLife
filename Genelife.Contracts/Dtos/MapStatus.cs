namespace Genelife.Api.DTOs;

public sealed class MapStatus
{
    public bool HasMap { get; set; }
    public string MapId { get; set; } = string.Empty;
    public int Version { get; set; }
    public int LayoutVersion { get; set; }
    public int Seed { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public float TileSize { get; set; }
    public int MinX { get; set; }
    public int MinY { get; set; }
    public int MaxX { get; set; }
    public int MaxY { get; set; }
    public int Buildings { get; set; }
    public int OccupiedTiles { get; set; }
    public int ReservedTiles { get; set; }
    public int UnplacedBuildings { get; set; }
    public int HealthIssues { get; set; }
    public List<MapBuildingStatus> BuildingList { get; set; } = new();
    public List<MapUnplacedBuildingStatus> Unplaced { get; set; } = new();
}

public sealed class MapUnplacedBuildingStatus
{
    public ulong NetworkId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string District { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
}

public sealed class MapSummaryStatus
{
    public string MapId { get; set; } = string.Empty;
    public int Version { get; set; }
    public int Buildings { get; set; }
    public int OccupiedTiles { get; set; }
    public int UnplacedBuildings { get; set; }
    public int HealthIssues { get; set; }
}

public sealed class MapBuildingStatus
{
    public ulong NetworkId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string District { get; set; } = string.Empty;
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int EntryX { get; set; }
    public int EntryY { get; set; }
    public ulong? OwnerNetworkId { get; set; }

    /// <summary>
    /// The building's per-building revision: one int, bumped by the server whenever any of the
    /// building's attributes change. It is the invalidation key for a client's detail cache —
    /// a payload with a different revision than the cached record replaces that record even
    /// inside its TTL.
    ///
    /// <para><b>0 means "not published" and is never a real revision.</b> A server that predates
    /// this field omits it (deserialises as 0); the current server publishes 1 for a freshly
    /// generated building and increments on the first read that observes an attribute change.</para>
    ///
    /// <para>Per building, not per world, so a single hovered record can move without purging the
    /// chunk cache. The values are aggregateable when a whole-screen <c>since</c> read is wanted:
    /// the maximum over the buildings of a chunk is that chunk's revision.</para>
    /// </summary>
    public int Revision { get; set; }

    /// <summary>
    /// The building's storey count as a DISPLAY fact: how many floors it occupies.
    ///
    /// <para><b>null means "not published" and is never a floor count.</b> A server that predates
    /// this field omits it (deserialises as null); the current server publishes an integer &gt;= 1
    /// for every placed building, derived from the building's kind, footprint and capacity in
    /// <c>BuildingFloors</c> — never stored, never maintained by a tick. 0 is not a value either:
    /// a building has at least one floor.</para>
    ///
    /// <para>It is not a simulation axis: no z coordinate, no chunk dimension, no selectable
    /// interior floor. It rides the per-building detail surface, and a client treats a change like
    /// any other attribute — through <see cref="Revision"/>.</para>
    /// </summary>
    public int? Floors { get; set; }
}

public sealed class MapTileStatus
{
    public int X { get; set; }
    public int Y { get; set; }
    public string Flags { get; set; } = string.Empty;
}

public sealed class MapViewportStatus
{
    public int MinX { get; set; }
    public int MinY { get; set; }
    public int MaxX { get; set; }
    public int MaxY { get; set; }
    public List<MapBuildingStatus> Buildings { get; set; } = new();
    public List<MapTileStatus> Tiles { get; set; } = new();
}

public sealed class MapHealthStatus
{
    public int Issues { get; set; }
    public List<MapIssueStatus> Items { get; set; } = new();
}

public sealed class MapIssueStatus
{
    public ulong? NetworkId { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public int? X { get; set; }
    public int? Y { get; set; }
}
