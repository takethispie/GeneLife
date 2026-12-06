using Arch.Core;
using Genelife.Components.Gen;
using Genelife.Components.Map;

namespace Genelife.Map;

/// <summary>
/// The single validated path for attaching a building placement. It updates the
/// derived <see cref="WorldMap"/> and never performs I/O or event writes.
/// </summary>
public sealed class BuildingPlacementService
{
    private readonly World world;
    private readonly WorldMap map;

    public BuildingPlacementService(World world, WorldMap map)
    {
        this.world = world;
        this.map = map;
    }

    public PlacementResult TryPlace(
        Entity building,
        NetworkId buildingId,
        BuildingKind kind,
        Footprint footprint,
        string district,
        TileCoord? desiredAnchor = null,
        TileCoord? desiredEntry = null)
    {
        if (map.TryGetPlacement(buildingId, out _))
            return PlacementResult.Fail(PlacementError.DuplicateNetworkId, $"Building {buildingId.Value} already has a placement.");

        TileCoord anchor;
        MapLot? lot;
        string? message;

        if (desiredAnchor is { } requested)
        {
            var error = map.CanPlace(kind, footprint, requested, district, out lot, out message);
            if (error != PlacementError.None)
                return PlacementResult.Fail(error, message);
            anchor = requested;
        }
        else
        {
            var error = map.TryChooseAnchor(kind, footprint, district, out anchor, out lot, out message);
            if (error != PlacementError.None)
                return PlacementResult.Fail(error, message);
        }

        var entry = desiredEntry ?? map.ChooseEntry(footprint, anchor);
        if (!map.IsWalkable(entry))
        {
            if (desiredEntry is not null)
                return PlacementResult.Fail(PlacementError.EntryBlocked, $"Entry {entry} is not walkable.");

            entry = map.ChooseEntry(footprint, anchor);
            if (!map.IsWalkable(entry))
                return PlacementResult.Fail(PlacementError.EntryBlocked, "No walkable entry is adjacent to the footprint.");
        }

        if (world.Has<Placement>(building))
            world.Remove<Placement>(building);

        var placement = map.Place(buildingId, kind, footprint, anchor, entry, lot?.Id);
        world.Add(building, placement);
        if (!world.Has<NetworkId>(building))
            world.Add(building, buildingId);

        return PlacementResult.Ok(placement, lot?.Id);
    }

    /// <summary>
    /// Place a building <b>near</b> a desired spot (GLF-83): try the desired anchor, then search outward in
    /// rings up to <paramref name="radius"/> for the first placeable anchor in the same district.
    ///
    /// <para><b>Why not <c>desiredAnchor</c>:</b> that parameter is a demand — "place exactly here or fail" —
    /// so passing a home's anchor (a lot a house already occupies) fails on the first attempt. Siting a
    /// workplace means "inside this district's walk budget", which is a search, not a coordinate. Failure
    /// reports how far it looked, so a world that could not site a building says why.</para>
    /// </summary>
    public PlacementResult TryPlaceNear(
        Entity building,
        NetworkId buildingId,
        BuildingKind kind,
        Footprint footprint,
        string district,
        TileCoord desired,
        int radius)
    {
        if (map.TryGetPlacement(buildingId, out _))
            return PlacementResult.Fail(PlacementError.DuplicateNetworkId, $"Building {buildingId.Value} already has a placement.");

        var searched = 0;
        for (var ring = 0; ring <= radius; ring++)
        {
            foreach (var candidate in Ring(desired, ring))
            {
                if (!map.IsInBounds(candidate))
                    continue;
                searched++;
                if (map.CanPlace(kind, footprint, candidate, district, out _, out _) == PlacementError.None)
                    return TryPlace(building, buildingId, kind, footprint, district, desiredAnchor: candidate);
            }
        }

        return PlacementResult.Fail(
            PlacementError.NoAvailableLot,
            $"No placeable {kind} anchor within {radius} tiles of {desired} (searched {searched} tiles).");
    }

    /// <summary>The tiles at exactly <paramref name="ring"/> Manhattan distance from a centre, in a stable order.</summary>
    private static IEnumerable<TileCoord> Ring(TileCoord centre, int ring)
    {
        if (ring == 0)
        {
            yield return centre;
            yield break;
        }

        for (var dx = -ring; dx <= ring; dx++)
        {
            var dy = ring - Math.Abs(dx);
            yield return new TileCoord(centre.X + dx, centre.Y + dy);
            if (dy != 0)
                yield return new TileCoord(centre.X + dx, centre.Y - dy);
        }
    }

    public PlacementResult PlaceInZone(
        Entity building,
        NetworkId buildingId,
        BuildingKind kind,
        Footprint footprint,
        string district) =>
        TryPlace(building, buildingId, kind, footprint, district);

    public PlacementResult RestorePlacement(Entity building, NetworkId buildingId, Placement placement)
    {
        if (map.TryGetPlacement(buildingId, out _))
            return PlacementResult.Fail(PlacementError.DuplicateNetworkId, $"Building {buildingId.Value} already has a placement.");

        if (!map.IsInBounds(placement.Anchor) || !map.IsInBounds(placement.Entry))
            return PlacementResult.Fail(PlacementError.OutOfBounds, $"Placement {placement.Anchor} is outside the map.");

        foreach (var tile in placement.Tiles())
        {
            if (map.BuildingAt(tile) != default)
                return PlacementResult.Fail(PlacementError.Occupied, $"Tile {tile} is already occupied.");
        }

        map.RestorePlacement(buildingId, placement);
        if (world.Has<Placement>(building))
            world.Get<Placement>(building) = placement;
        else
            world.Add(building, placement);
        if (!world.Has<NetworkId>(building))
            world.Add(building, buildingId);

        return PlacementResult.Ok(placement);
    }

    public bool Remove(NetworkId buildingId)
    {
        return map.Remove(buildingId);
    }

    public bool TryReserveLot(LotId lotId, NetworkId buildingId, out MapLot? lot) =>
        map.TryReserveLot(lotId, buildingId, out lot);

    public void ReleaseLot(LotId lotId) => map.ReleaseLot(lotId);

    public List<PlacementIssue> Validate() => map.Reconcile(world);
}

public sealed class MapContext
{
    public MapContext(
        World world,
        MapOptions options,
        MapGenerationOptions generationOptions,
        GeneratedMap generated,
        WorldMap map)
    {
        World = world;
        Options = options;
        GenerationOptions = generationOptions;
        Generated = generated;
        Map = map;
        Random = new SimulationRandom(options.Seed);
        Placement = new BuildingPlacementService(world, map);
    }

    public World World { get; }
    public MapOptions Options { get; private set; }
    public MapGenerationOptions GenerationOptions { get; }
    public GeneratedMap Generated { get; private set; }
    public WorldMap Map { get; }
    public BuildingPlacementService Placement { get; }
    public SimulationRandom Random { get; }
    public int Version => Map.Version;

    public void LoadRestored(GeneratedMap generated, int version)
    {
        Options = generated.Options;
        Generated = generated;
        Map.Load(generated, version);
    }

    /// <summary>
    /// Builds a world's map. Since PR #339 the whole tile plane is materialised here, so the cost is
    /// the extent: the product extent (<see cref="MapOptions.Default"/>, 16,000²) is minutes of CPU.
    /// <para>
    /// Building that extent is therefore an explicit act — <paramref name="allowProductExtent"/> —
    /// and not something a caller can do by accident. A unit test that only needs a world to stand
    /// on passes <see cref="MapOptions.Scaffold"/>; a test that genuinely asserts product-extent
    /// behaviour is a <c>Scenario</c> test and opts in; the API host opts in once, in <c>Program.cs</c>.
    /// </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The options describe the product extent (or larger) and <paramref name="allowProductExtent"/> is
    /// <see langword="false"/>. The message says what to do instead.
    /// </exception>
    public static MapContext Generate(
        World world,
        MapOptions? options = null,
        MapGenerationOptions? generationOptions = null,
        bool allowProductExtent = false)
    {
        options ??= MapOptions.Default;
        generationOptions ??= MapGenerationOptions.Default;

        if (!allowProductExtent && IsAtProductExtent(options))
            throw new InvalidOperationException(ProductExtentRefusal(options));

        var generated = new MapGenerator().Generate(options, generationOptions);
        var map = new WorldMap();
        map.Load(generated, options.Version);
        return new MapContext(world, options, generationOptions, generated, map);
    }

    /// <summary>
    /// Builds the world's map around a tile plane it did <b>not</b> generate — the plane decoded from the
    /// world's stored payload at boot (P1, <c>docs/plans/event-sourced-world-state.md</c> §5). The plane is
    /// the saved world's terrain, so there is nothing to generate and nothing to gate: the product-extent
    /// refusal exists to stop a caller paying minutes of CPU for a real world by accident, and decoding
    /// pays none. Everything the plane does not carry is rebuilt from the spec by
    /// <see cref="MapGenerator.Adopt"/>.
    /// </summary>
    public static MapContext Adopt(
        World world,
        MapOptions options,
        MapGenerationOptions generationOptions,
        TileFlags[] plane)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(generationOptions);
        ArgumentNullException.ThrowIfNull(plane);

        var generated = new MapGenerator().Adopt(options, generationOptions, plane);
        var map = new WorldMap();
        map.Load(generated, options.Version);
        return new MapContext(world, options, generationOptions, generated, map);
    }

    /// <summary>
    /// Whether these options ask for a world as large as (or larger than) the product's own extent in
    /// either dimension. The product extent is read from <see cref="MapOptions.Default"/> and never
    /// restated (the V3 rule), so a future resize moves this gate with it.
    /// </summary>
    public static bool IsAtProductExtent(MapOptions options) =>
        options.Width >= MapOptions.Default.Width || options.Height >= MapOptions.Default.Height;

    /// <summary>
    /// The refusal, worded as an instruction: the three ways to get a world are a scaffold extent, a
    /// <c>Scenario</c> tag with the opt-in, or the opt-in itself where a real world is the point.
    /// </summary>
    private static string ProductExtentRefusal(MapOptions options) =>
        $"Refusing to generate a {options.Width}x{options.Height} world: that is the product extent " +
        $"({MapOptions.Default.Width}x{MapOptions.Default.Height}) or larger, and building it is the " +
        "deliberate act of creating a real world (minutes of CPU since generation became eager). " +
        "Do one of: use MapOptions.Scaffold (256x256) if the test only needs a world to stand on; " +
        "tag the test [Trait(\"Category\", \"Scenario\")] and opt in, if it genuinely asserts " +
        "product-extent behaviour; or opt in with allowProductExtent: true " +
        "(SimulationEngine.AllowProductExtent) where a real world is the point - the API host opts in " +
        "once, in Program.cs.";
}
