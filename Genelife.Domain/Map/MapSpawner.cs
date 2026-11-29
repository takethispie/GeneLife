using Arch.Core;
using Genelife.Components.Gen;
using Genelife.Components.Map;

namespace Genelife.Map;

public static class MapSpawner
{
    public static TileCoord FindSpawn(MapContext map, ulong sequence)
    {
        var candidates = map.Generated.SpawnPoints;
        if (candidates.Count > 0)
        {
            var nonNegative = candidates.Where(tile => tile.X >= 0 && tile.Y >= 0).ToList();
            var ordered = nonNegative.Count > 0 ? nonNegative : candidates;
            var start = (int)(sequence % (ulong)ordered.Count);
            for (var i = 0; i < ordered.Count; i++)
            {
                var tile = ordered[(start + i) % ordered.Count];
                if (map.Map.IsWalkable(tile))
                    return tile;
            }
        }

        if (map.Map.IsWalkable(TileCoord.Zero))
            return TileCoord.Zero;

        var bounds = map.Options.Bounds;
        var center = bounds.Clamp(TileCoord.Zero);
        var maxRadius = Math.Max(bounds.Width, bounds.Height);
        for (var radius = 1; radius <= maxRadius; radius++)
        {
            for (var y = -radius; y <= radius; y++)
            {
                for (var x = -radius; x <= radius; x++)
                {
                    if (Math.Max(Math.Abs(x), Math.Abs(y)) != radius)
                        continue;
                    var tile = center.Offset(x, y);
                    if (bounds.Contains(tile) && map.Map.IsWalkable(tile))
                        return tile;
                }
            }
        }

        return center;
    }

    /// <summary>
    /// The distribution rule a new genos is placed by: a <b>uniform, deterministic
    /// scatter over the whole ruled extent</b>, on a walkable tile.
    ///
    /// <para>
    /// The initial population must occupy distinct, plausible places, not one point.
    /// The pre-fix rule used <see cref="FindSpawn"/>, which round-robins a genos
    /// across <see cref="GeneratedMap.SpawnPoints"/> — the small town anchor set
    /// clustered on the tiles near the origin — so all 5,000 genoses of a 32000²
    /// world collapsed onto 4 tiles. That is a town, not a world, and it made
    /// individual-agent rendering impossible on live data.
    /// </para>
    ///
    /// <para>
    /// <b>Why uniform scatter.</b> The simulation has no settlement-detection or
    /// road-following placement model, and the seed buildings themselves are parked
    /// by lot id in one corner of the map, so "place each genos at its home entry"
    /// collapses just as hard. A uniform scatter is the honest, stated placeholder:
    /// 5,000 genoses over a 32000² extent is sparse <i>by design</i> (≈1 per 200,000
    /// tiles), and a scatter puts each one on its own tile across the full extent
    /// rather than inventing a settlement structure the simulation does not model.
    /// It is not left emergent: this rule is the rule.
    /// </para>
    ///
    /// <para>
    /// The tile is a pure function of <c>(world seed, sequence)</c>, so the same
    /// world and the same genos always land on the same place — deterministic across
    /// processes and machines, which the golden/determinism tests rely on. Water
    /// tiles are rejected with a deterministic retry; occupied tiles (buildings) are
    /// rejected by <see cref="WorldMap.IsWalkable"/> the same way. Cost is O(1) per
    /// placement (the world is ~98% walkable land, so the first draw almost always
    /// lands).
    /// </para>
    /// </summary>
    /// <param name="map">The generated world to scatter over.</param>
    /// <param name="sequence">
    /// The genos's stable sequence (its network id). Two genoses with different
    /// sequences land on different tiles with overwhelming probability.
    /// </param>
    public static TileCoord FindScatteredTile(MapContext map, ulong sequence)
    {
        var bounds = map.Options.Bounds;
        for (var attempt = 0; attempt < ScatterAttempts; attempt++)
        {
            var tile = Scatter(bounds, sequence, map.Options.Seed, attempt);
            if (map.Map.IsWalkable(tile))
                return tile;
        }

        // A world that is (almost) entirely water, or degenerate bounds: fall back
        // to the town anchor rather than return an unwalkable tile.
        return FindSpawn(map, sequence);
    }

    /// <summary>Deterministic retry budget for <see cref="FindScatteredTile"/>.</summary>
    private const int ScatterAttempts = 32;

    private static TileCoord Scatter(MapBounds bounds, ulong sequence, int seed, int attempt)
    {
        var hash = Mix(unchecked(
            sequence * 0x9E3779B97F4A7C15UL ^
            (ulong)(uint)seed * 0xC2B2AE3D27D4EB4FUL +
            (ulong)(uint)attempt * 0xD1B54A32D192ED03UL));

        var width = (ulong)bounds.Width;
        var height = (ulong)bounds.Height;
        var x = bounds.MinX + (int)(hash % width);
        var y = bounds.MinY + (int)((hash >> 32) % height);
        return new TileCoord(x, y);
    }

    /// <summary>splitmix64 finalizer — an avalanche mix so neighbouring sequences are uncorrelated.</summary>
    private static ulong Mix(ulong z)
    {
        unchecked
        {
            z += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }

    /// <summary>
    /// Place a newly created genos on a walkable tile of the world extent (see
    /// <see cref="FindScatteredTile"/>), recording both its tile and its world-space
    /// position.
    /// </summary>
    public static void PlaceGenos(World world, Entity genos, MapContext map, ulong sequence)
    {
        var tile = FindScatteredTile(map, sequence);
        if (world.Has<TilePosition>(genos))
            world.Get<TilePosition>(genos) = new TilePosition(tile);
        else
            world.Add(genos, new TilePosition(tile));

        var (x, y) = map.Options.ToWorld(tile);
        if (world.Has<Location>(genos))
            world.Get<Location>(genos) = new Location(x, y);
        else
            world.Add(genos, new Location(x, y));
    }

    public static void PlaceGenosAt(World world, Entity genos, MapContext map, TileCoord tile)
    {
        if (world.Has<TilePosition>(genos))
            world.Get<TilePosition>(genos) = new TilePosition(tile);
        else
            world.Add(genos, new TilePosition(tile));

        var (x, y) = map.Options.ToWorld(tile);
        if (world.Has<Location>(genos))
            world.Get<Location>(genos) = new Location(x, y);
        else
            world.Add(genos, new Location(x, y));
    }
}
