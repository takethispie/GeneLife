using Arch.Core;
using Genelife.Components.Gen;
using Genelife.Components.Map;

namespace Genelife.Map;

/// <summary>
/// The world-generation rule for <b>where a new genos stands</b> — the initial
/// population, immigration, admin adds and engine immigrants all land through
/// <see cref="PlaceGenos"/>, so this is the one place the distribution is decided.
///
/// <para>
/// The rule is a <b>settlement model</b>: the population is clustered into a small
/// number of compact towns rather than smeared over the whole ruled extent. See
/// <see cref="FindSettlementTile"/> for the rule and its rationale, and
/// <c>docs/research/initial-population-distribution.md</c> for the numbers.
/// </para>
/// </summary>
public static class MapSpawner
{
    /// <summary>
    /// Radius, in tiles, of the <b>capital</b> settlement — the city centred on the
    /// world origin <c>(0,0)</c>. The origin is the map's spawn anchor and the tile
    /// the client's camera opens on, so the capital is what a player sees first.
    /// </summary>
    public const int CapitalRadius = 160;

    /// <summary>
    /// Share of the population that lives in the capital, as a percentage of the
    /// draw. The remainder is spread evenly over the satellite towns.
    /// </summary>
    public const int CapitalSharePercent = 60;

    /// <summary>Number of satellite towns, excluding the capital.</summary>
    public const int SatelliteCount = 6;

    /// <summary>Radius, in tiles, of each satellite town.</summary>
    public const int SatelliteRadius = 60;

    /// <summary>
    /// Distance of each satellite town centre from the world origin, as a fraction
    /// of the world's smaller side. At the ruled 32000² extent that is 8,000 tiles —
    /// far enough that the towns read as distinct places, close enough to stay in
    /// the ruled world.
    /// </summary>
    private const double SatelliteDistanceFraction = 0.25;

    /// <summary>Deterministic retry budget for the walkable draw inside a settlement.</summary>
    private const int PlacementAttempts = 24;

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
    /// The distribution rule a new genos is placed by: <b>agents live in settlements</b>
    /// — compact towns — and the largest of them (the capital) is centred on the world
    /// origin, which is the map's spawn anchor and the client's default view.
    ///
    /// <para>
    /// <b>Why settlements, not a uniform scatter.</b> Two earlier rules were wrong in the
    /// same direction, in opposite ways. The first round-robined
    /// <see cref="GeneratedMap.SpawnPoints"/> — the ≤9-tile town anchor next to the
    /// origin — so all 5,000 agents of a ruled world stood on 4 tiles (a town, not a
    /// world). The second scattered them <i>uniformly over the whole extent</i>, which is
    /// defensible arithmetic (5,000 over 32000² is ≈1 per 200,000 tiles) and visually
    /// empty: a screen at the city holds 0–3 of them, so the client's agent layer
    /// faithfully draws nothing. A population simulation wants neither — it wants
    /// <b>settlements</b>. People live near each other, so the population is clustered
    /// into towns.
    /// </para>
    ///
    /// <para>
    /// <b>The rule.</b> A genos is assigned to a settlement and then stands on a
    /// walkable tile drawn uniformly (by area) inside that settlement's disc:
    /// </para>
    /// <list type="bullet">
    ///   <item>
    ///     <b>Capital</b> — centre <c>(0,0)</c> (the world origin, the map's spawn anchor
    ///     and the client's default view), radius <see cref="CapitalRadius"/> tiles,
    ///     holding <see cref="CapitalSharePercent"/>% of the population.
    ///   </item>
    ///   <item>
    ///     <b>Satellites</b> — <see cref="SatelliteCount"/> towns of radius
    ///     <see cref="SatelliteRadius"/> tiles, spread evenly on a ring at
    ///     <see cref="SatelliteDistanceFraction"/> of the world's smaller side from the
    ///     origin, splitting the remaining population. They are why some agents are
    ///     meant to be elsewhere: a single-city world is more honest than a smear, but
    ///     a world with towns is what the simulation is heading for, and leaving the
    ///     rest of the map entirely empty would be its own lie.
    ///   </item>
    /// </list>
    ///
    /// <para>
    /// <b>Determinism and cost.</b> The tile is a pure function of
    /// <c>(world seed, sequence, bounds)</c>: the same world and the same genos always
    /// land on the same place, across processes and machines. Water and occupied
    /// (building) tiles are rejected by <see cref="WorldMap.IsWalkable"/> with a
    /// deterministic retry, falling back to a spiral around the settlement centre and
    /// then to the town anchor. Cost is O(1) per placement — the world is ~98% walkable
    /// land, so the first draw almost always lands.
    /// </para>
    /// </summary>
    /// <param name="map">The generated world.</param>
    /// <param name="sequence">
    /// The genos's stable sequence (its network id). Two genoses with different
    /// sequences land on different tiles with overwhelming probability.
    /// </param>
    public static TileCoord FindSettlementTile(MapContext map, ulong sequence)
    {
        var bounds = map.Options.Bounds;
        var hash = Mix(unchecked(
            sequence * 0x9E3779B97F4A7C15UL ^
            (ulong)(uint)map.Options.Seed * 0xC2B2AE3D27D4EB4FUL));

        var settlement = ChooseSettlement(bounds, hash);

        // A uniform draw inside the settlement disc (radius scaled by sqrt so the area
        // density is uniform, not centre-heavy).
        for (var attempt = 0; attempt < PlacementAttempts; attempt++)
        {
            var tile = DrawInDisc(settlement, hash, attempt);
            if (bounds.Contains(tile) && map.Map.IsWalkable(tile))
                return tile;
        }

        // Degenerate case (a world that is (almost) entirely water, or a settlement
        // larger than the world): a deterministic spiral out from the centre.
        if (TrySpiral(map, bounds, settlement.AnchorX, settlement.AnchorY, settlement.Radius, out var spiral))
            return spiral;

        return FindSpawn(map, sequence);
    }

    /// <summary>One settlement: a centre tile and a radius, in tiles.</summary>
    private readonly record struct Settlement(int AnchorX, int AnchorY, int Radius);

    /// <summary>
    /// The fixed, deterministic settlement layout for a world: capital first, then the
    /// satellites. Depends only on the bounds, so two processes agree exactly.
    /// </summary>
    private static Settlement[] SettlementLayout(MapBounds bounds)
    {
        var halfSide = Math.Max(1, Math.Min(bounds.Width, bounds.Height) / 2);
        var settlements = new Settlement[1 + SatelliteCount];

        // The capital's radius never exceeds the world, so a small (scaffold) world
        // still gets a usable — if truncated — town rather than an all-rejects disc.
        settlements[0] = new Settlement(0, 0, Math.Min(CapitalRadius, halfSide));

        var distance = Math.Max(1, (int)(Math.Min(bounds.Width, bounds.Height) * SatelliteDistanceFraction));
        for (var i = 0; i < SatelliteCount; i++)
        {
            var angle = Math.Tau * i / SatelliteCount;
            settlements[i + 1] = new Settlement(
                (int)Math.Round(Math.Cos(angle) * distance),
                (int)Math.Round(Math.Sin(angle) * distance),
                Math.Min(SatelliteRadius, halfSide));
        }

        return settlements;
    }

    /// <summary>
    /// Picks a settlement from the deterministic hash: the capital for the first
    /// <see cref="CapitalSharePercent"/>% of the draw, otherwise a satellite chosen
    /// evenly.
    /// </summary>
    private static Settlement ChooseSettlement(MapBounds bounds, ulong hash)
    {
        var settlements = SettlementLayout(bounds);
        var draw = (int)(hash % 100UL);
        if (draw < CapitalSharePercent || SatelliteCount == 0)
            return settlements[0];

        var index = 1 + (int)((hash >> 8) % (ulong)SatelliteCount);
        return settlements[index];
    }

    private static TileCoord DrawInDisc(Settlement settlement, ulong hash, int attempt)
    {
        // u1 and u2 must be INDEPENDENT uniforms. Deriving both from shifted ranges of
        // one 64-bit value makes them equal (both ≈ hash / 2^64), which collapses the
        // disc draw onto the spiral r = R·√(θ/2π) and piles agents onto a handful of
        // tiles. So u2 gets its own avalanche mix.
        var h = Mix(hash + (ulong)(uint)attempt * 0xD1B54A32D192ED03UL);
        var u1 = (h >> 11) * (1.0 / 9007199254740992.0);         // [0, 1)
        var u2 = (Mix(h) >> 11) * (1.0 / 9007199254740992.0);    // [0, 1), independent of u1

        var radius = Math.Sqrt(u1) * settlement.Radius;
        var angle = u2 * Math.Tau;
        return new TileCoord(
            settlement.AnchorX + (int)Math.Round(radius * Math.Cos(angle)),
            settlement.AnchorY + (int)Math.Round(radius * Math.Sin(angle)));
    }

    /// <summary>
    /// Walks outward from a settlement centre in a deterministic square-ring order and
    /// returns the first walkable tile in bounds. Bounded by <paramref name="radius"/>
    /// so it cannot scan the whole world.
    /// </summary>
    private static bool TrySpiral(
        MapContext map, MapBounds bounds, int anchorX, int anchorY, int radius, out TileCoord tile)
    {
        tile = default;
        var maxRadius = Math.Min(radius, Math.Max(bounds.Width, bounds.Height));
        for (var r = 0; r <= maxRadius; r++)
        {
            for (var y = -r; y <= r; y++)
            {
                for (var x = -r; x <= r; x++)
                {
                    if (Math.Max(Math.Abs(x), Math.Abs(y)) != r)
                        continue;
                    var candidate = new TileCoord(anchorX + x, anchorY + y);
                    if (bounds.Contains(candidate) && map.Map.IsWalkable(candidate))
                    {
                        tile = candidate;
                        return true;
                    }
                }
            }
        }

        return false;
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
    /// Place a newly created genos in a settlement (see <see cref="FindSettlementTile"/>),
    /// recording both its tile and its world-space position.
    /// </summary>
    public static void PlaceGenos(World world, Entity genos, MapContext map, ulong sequence)
    {
        var tile = FindSettlementTile(map, sequence);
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
