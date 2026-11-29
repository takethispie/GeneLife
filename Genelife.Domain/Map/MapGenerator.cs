using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Genelife.Map;

/// <summary>
/// Deterministic map structure generator. Produces terrain, roads, lots and
/// spawn points; never creates buildings.
///
/// Generation is a pure function of the coordinate (Rule 1 of
/// <c>docs/research/world-scale-migration-32000.md</c> §4.1): the generator no
/// longer materialises a dense <c>TileFlags[width * height]</c> grid, so a world
/// can be classified for a coordinate without the world existing as an array.
/// Water is no longer the exception that rule left behind — it is a per-coordinate
/// predicate (<see cref="WaterField"/>), not a sequential rejection sample, so
/// there is now <b>no</b> per-world structure in the generator at all and a chunk
/// costs <c>O(chunkSize^2)</c> at any coordinate.
/// </summary>
public sealed class MapGenerator
{
    /// <summary>
    /// Generator algorithm version.<br/>
    /// This is part of the world's canonical signature, so it MUST be bumped
    /// whenever <see cref="Generate"/> (via <see cref="Classify"/>, the water
    /// field, or the zone rule) starts producing a different result for a
    /// coordinate. A signature is only sound while a deterministic function's
    /// identity is exactly its inputs, so leaving this constant behind would let
    /// two different worlds share a signature that lies. Bump it — never recompute
    /// the tiles into the signature to "prove" a change.<br/>
    /// <b>5</b> — zoning moved from a lot-index quota to a spatial rule
    /// (centre-distance bands + coarse hash); see
    /// <c>docs/research/road-network-zoning.md</c> §6.1. The terrain is unchanged
    /// (the tile digests do not move), but the lots' zones and the signature do.<br/>
    /// <b>6</b> — the road network became tiered over a density/region field
    /// (§6.2-6.4): arterials + ring collectors + the dense core grid, the
    /// residential lattice unchanged, a coarser industrial lattice with routed
    /// links, and routed lanes only in nature. The terrain DOES move this time
    /// (roads are no longer a single uniform lattice), so the golden tile digests
    /// are re-pinned in the same change and the spec string carries the new
    /// region/arterial/lane options.
    /// </summary>
    public const int GeneratorVersion = 6;

    public GeneratedMap Generate(MapOptions options, MapGenerationOptions? generationOptions = null)
    {
        generationOptions ??= MapGenerationOptions.Default;
        var bounds = options.Bounds;

        var water = new WaterField(bounds, generationOptions, options.Seed);
        var network = RoadNetwork.Build(options, generationOptions, (x, y) => water.IsWater(new TileCoord(x, y)));
        var tiles = TileGrid.Lazy(bounds, tile => Classify(tile, bounds, water, network));
        var lots = BuildLots(bounds, generationOptions);
        AssignZones(lots, bounds, options.Seed, generationOptions);
        var spawns = BuildSpawnPoints(tiles, bounds);
        var signature = ComputeSignature(options, generationOptions);

        return new GeneratedMap
        {
            Options = options,
            Tiles = tiles,
            Lots = lots,
            SpawnPoints = spawns,
            CanonicalSignature = signature,
            RoadNetwork = network,
            RoadSpacing = Math.Max(4, generationOptions.RoadSpacing)
        };
    }

    /// <summary>
    /// The single tile classifier. Terrain is land unless the tile is drawn by the
    /// tiered road network, or is water, or falls on its region's lattice. The
    /// historic carve order is preserved: water still beats the lattice (a water
    /// tile on a road line stays water), but a stored SEGMENT beats water — a
    /// segment tile over water is a <b>bridge</b>, which is how §6.3's "none across
    /// water except at bridges" is expressed. The region lattice is the same
    /// <c>RoadSpacing</c> grid the generator always used in the core and residential
    /// bands, so a residential tile far from any segment classifies exactly as it
    /// did before.
    /// </summary>
    private static TileFlags Classify(
        TileCoord tile,
        MapBounds bounds,
        WaterField water,
        RoadNetwork network)
    {
        if (!bounds.Contains(tile))
            return TileFlags.None;

        if (network.IsSegmentRoad(tile.X, tile.Y))
            return TileFlags.Land | TileFlags.Road;

        if (water.IsWater(tile))
            return TileFlags.Water;

        if (network.IsLatticeRoad(tile.X, tile.Y))
            return TileFlags.Land | TileFlags.Road;

        return TileFlags.Land;
    }

    /// <summary>
    /// Water as a pure predicate of the coordinate — the last exception to Rule 1
    /// (§4.1) removed.
    ///
    /// <para>
    /// The historical water fill was a global sequential rejection sample: it drew
    /// random tiles over the whole world until it had placed
    /// <c>Area × WaterFraction</c> of them. That is inherently <c>O(world area)</c>
    /// — it cannot be chunked, holds an <c>O(area)</c> <c>HashSet</c> (~20.5e6
    /// entries at 32000², hundreds of MB, rehashed ~20 times) and made a 32000²
    /// world take tens of minutes. A predicate is <c>O(1)</c> per tile instead.
    /// </para>
    ///
    /// <para>
    /// <b>The water layout is not preserved, and cannot be.</b> A global sequential
    /// sample has no closed form; no <c>O(1)</c> predicate can reproduce its output
    /// bit-for-bit. What is preserved is the <i>intent</i>: scattered water whose
    /// <b>expected</b> fraction over the world is <see cref="MapGenerationOptions.WaterFraction"/>,
    /// no water in the centre 1/8 region (the spawn area), and no water inside a lot
    /// interior (a lot is a buildable parcel — water on it makes it unbuildable, the
    /// failure mode fixed by <c>docs/research/building-sizing-and-world-scale.md</c>
    /// Part 1.3). This is why <see cref="MapGenerator.GeneratorVersion"/> moves with
    /// this change and every golden fixture is re-pinned in the same commit.
    /// </para>
    ///
    /// <para>
    /// A speckle (a hashed threshold) is used rather than smoothed value noise on
    /// purpose: value noise's bilinear interpolation is not uniformly distributed,
    /// so no closed-form threshold would satisfy the "expected fraction equals
    /// <c>WaterFraction</c>" contract. A good integer hash is uniform, so
    /// <c>expected water tiles = candidate tiles × threshold = Area × WaterFraction</c>
    /// exactly, and that is what the tests pin.
    /// </para>
    /// </summary>
    private readonly struct WaterField
    {
        private readonly int seed;
        private readonly int spacing;
        private readonly bool enabled;
        private readonly double threshold;
        private readonly int centreX;
        private readonly int centreY;

        public WaterField(MapBounds bounds, MapGenerationOptions options, int seed)
        {
            this.seed = seed;
            spacing = Math.Max(4, options.RoadSpacing);
            centreX = bounds.Width / 8;
            centreY = bounds.Height / 8;
            enabled = options.WaterFraction > 0f;
            threshold = enabled ? ComputeThreshold(bounds, options.WaterFraction, spacing, centreX, centreY) : 0d;
        }

        public bool IsWater(TileCoord tile)
        {
            if (!enabled)
                return false;

            // A lot interior (off the road grid) is a buildable parcel: keep it dry.
            if (Mod(tile.X, spacing) != 0 && Mod(tile.Y, spacing) != 0)
                return false;

            // No water in the centre 1/8 region — it protects the spawn area.
            if (Math.Abs(tile.X) < centreX && Math.Abs(tile.Y) < centreY)
                return false;

            return Noise01(tile.X, tile.Y) < threshold;
        }

        /// <summary>
        /// <c>WaterFraction × Area ÷ (tiles that can carry water)</c>, so the
        /// expected number of water tiles over the whole world is exactly the
        /// historical target. Capped at 1: if the world is so small that the dry
        /// constraints leave fewer candidates than the target, every candidate
        /// becomes water and the fraction is as close as the rules allow.
        /// </summary>
        private static double ComputeThreshold(
            MapBounds bounds,
            float waterFraction,
            int spacing,
            int centreX,
            int centreY)
        {
            var target = bounds.Area * (double)waterFraction;

            var roadX = CountMultiples(bounds.MinX, bounds.MaxX, spacing);
            var roadY = CountMultiples(bounds.MinY, bounds.MaxY, spacing);
            var roadTiles = (long)roadX * bounds.Height + (long)roadY * bounds.Width - (long)roadX * roadY;

            // The centre exclusion removes the part of the road grid inside |x|,|y| < 1/8.
            var centreLoX = Math.Max(bounds.MinX, -(centreX - 1));
            var centreHiX = Math.Min(bounds.MaxX, centreX - 1);
            var centreLoY = Math.Max(bounds.MinY, -(centreY - 1));
            var centreHiY = Math.Min(bounds.MaxY, centreY - 1);
            var centreWidth = Math.Max(0, centreHiX - centreLoX + 1);
            var centreHeight = Math.Max(0, centreHiY - centreLoY + 1);
            var centreRoadX = CountMultiples(centreLoX, centreHiX, spacing);
            var centreRoadY = CountMultiples(centreLoY, centreHiY, spacing);
            var centreRoad = (long)centreRoadX * centreHeight + (long)centreRoadY * centreWidth
                - (long)centreRoadX * centreRoadY;

            var candidates = roadTiles - centreRoad;
            if (candidates <= 0)
                return 1d;

            return Math.Min(1d, target / candidates);
        }

        /// <summary>Inclusive count of multiples of <paramref name="spacing"/> in <c>[from, to]</c>.</summary>
        private static int CountMultiples(int from, int to, int spacing)
        {
            if (to < from)
                return 0;

            var lower = CeilDiv(from, spacing);
            var upper = FloorDiv(to, spacing);
            return upper < lower ? 0 : upper - lower + 1;
        }

        private static int FloorDiv(int value, int divisor)
        {
            var q = value / divisor;
            if (value % divisor != 0 && (value < 0) != (divisor < 0))
                q--;
            return q;
        }

        private static int CeilDiv(int value, int divisor) => -FloorDiv(-value, divisor);

        /// <summary>
        /// Uniform hash of the coordinate into <c>[0, 1)</c> — the "smoothed hash"
        /// of §4.1: a splitmix64 finalizer over <c>(x, y, seed)</c>, so neighbouring
        /// tiles are uncorrelated (an avalanche mix, not a smoothing filter).
        /// </summary>
        private double Noise01(int x, int y)
        {
            var h = unchecked(
                (ulong)(uint)x * 0x9E3779B97F4A7C15UL ^
                (ulong)(uint)y * 0xC2B2AE3D27D4EB4FUL ^
                (ulong)(uint)seed * 0x165667B19E3779F9UL);

            h = Mix(h);
            return (h >> 11) * (1.0 / 9007199254740992.0);
        }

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
    }

    private static List<MapLot> BuildLots(MapBounds bounds, MapGenerationOptions options)
    {
        var lots = new List<MapLot>();
        var spacing = Math.Max(4, options.RoadSpacing);
        var nextId = 1;

        var firstX = FirstMultipleAtOrAfter(bounds.MinX, spacing);
        var firstY = FirstMultipleAtOrAfter(bounds.MinY, spacing);

        for (var roadX = firstX; roadX + spacing <= bounds.MaxX; roadX += spacing)
        {
            for (var roadY = firstY; roadY + spacing <= bounds.MaxY; roadY += spacing)
            {
                var lotBounds = new MapBounds(
                    roadX + 1,
                    roadY + 1,
                    roadX + spacing - 1,
                    roadY + spacing - 1);

                if (lotBounds.Area < options.MinLotTiles)
                    continue;
                if (lotBounds.MaxX > bounds.MaxX || lotBounds.MaxY > bounds.MaxY)
                    continue;

                lots.Add(new MapLot
                {
                    Id = new LotId(nextId++),
                    Bounds = lotBounds,
                    Zone = MapZone.Mixed
                });
            }
        }

        return lots;
    }

    private static int FirstMultipleAtOrAfter(int value, int modulus)
    {
        var remainder = Mod(value, modulus);
        return remainder == 0 ? value : value + (modulus - remainder);
    }

    /// <summary>
    /// Assign each lot a <see cref="MapZone"/> <b>spatially</b>. Parks scatter by
    /// the hash; every other lot falls into a centre-distance ring — the normalised
    /// distance to the world centre, jittered by the coarse hash so the ring edges
    /// are irregular — with the classes ordered from the core outwards (Commercial,
    /// Civic, Education, Mixed, Residential, Industrial, Wilderness). A pure
    /// function of the coordinates and the seed; no lot-index quota, no state
    /// (Rule 1 of <c>docs/research/world-scale-migration-32000.md</c> §4.1;
    /// determinism §3 of <c>docs/research/road-network-zoning.md</c>).
    ///
    /// <para>
    /// The per-ring counts are exact shares of the settled lots. That is deliberate:
    /// the lot consumers place a building of kind K only on a K or
    /// <see cref="MapZone.Mixed"/> lot, so a purely random mix lets a small world
    /// (the 128² tests) occasionally run out of Civic or Commercial lots and fail a
    /// map create. Exact proportions keep every world buildable while the ring order
    /// keeps the assignment spatial.
    /// </para>
    /// </summary>
    private static void AssignZones(
        List<MapLot> lots,
        MapBounds bounds,
        int seed,
        MapGenerationOptions options)
    {
        if (lots.Count == 0)
            return;

        var centreX = (bounds.MinX + bounds.MaxX) / 2.0;
        var centreY = (bounds.MinY + bounds.MaxY) / 2.0;
        var halfWidth = Math.Max(1.0, bounds.Width / 2.0);
        var halfHeight = Math.Max(1.0, bounds.Height / 2.0);
        var cell = Math.Max(1, options.ZoneCellSize);
        var parkCutoff = options.ParkPercent / 100.0;

        // Parks scatter independently of the rings — a park can appear anywhere.
        var settled = new List<(MapLot Lot, double Key)>(lots.Count);
        foreach (var lot in lots)
        {
            var cx = (lot.Bounds.MinX + lot.Bounds.MaxX) / 2;
            var cy = (lot.Bounds.MinY + lot.Bounds.MaxY) / 2;

            if (ZoneNoise01(cx, cy, seed ^ 0x5041524B) < parkCutoff)
            {
                lot.Zone = MapZone.Park;
                continue;
            }

            var nx = (cx - centreX) / halfWidth;
            var ny = (cy - centreY) / halfHeight;
            var d = Math.Sqrt(nx * nx + ny * ny);

            // The coarse hash pushes the ring boundary in and out, so the bands read
            // as organic districts rather than perfect concentric circles.
            var jitter = (ZoneNoise01(FloorDiv(cx, cell), FloorDiv(cy, cell), seed ^ 0x52494E47) - 0.5)
                         * 2.0 * options.RingJitter;

            settled.Add((lot, d + jitter));
        }

        // Order from the centre outwards; the id tie-break makes it a total order, so
        // the result is reproducible across processes and machines.
        settled.Sort((a, b) =>
        {
            var c = a.Key.CompareTo(b.Key);
            return c != 0 ? c : a.Lot.Id.Value.CompareTo(b.Lot.Id.Value);
        });

        // Rings from the centre out, carrying the map's proportions. The running
        // percentage keeps the integer counts from drifting with rounding.
        var rings = new (MapZone Zone, int Percent)[]
        {
            (MapZone.Commercial, options.CommercialPercent),
            (MapZone.Civic, options.CivicPercent),
            (MapZone.Education, options.EducationPercent),
            (MapZone.Mixed, options.MixedPercent),
            (MapZone.Residential, options.ResidentialPercent),
            (MapZone.Industrial, options.IndustrialPercent),
            (MapZone.Wilderness, options.WildernessPercent)
        };

        var total = settled.Count;
        var running = 0;
        var start = 0;
        foreach (var (zone, percent) in rings)
        {
            running += percent;
            var end = Math.Clamp(total * running / 100, start, total);
            for (var i = start; i < end; i++)
                settled[i].Lot.Zone = zone;
            start = end;
        }

        // Any rounding remainder (when the ring percentages sum to under 100) belongs
        // to the broad settled middle.
        for (var i = start; i < total; i++)
            settled[i].Lot.Zone = MapZone.Residential;
    }

    private static int FloorDiv(int value, int divisor)
    {
        var q = value / divisor;
        if (value % divisor != 0 && (value < 0) != (divisor < 0))
            q--;
        return q;
    }

    /// <summary>
    /// Uniform hash of the coordinate into <c>[0, 1)</c> — a splitmix64 finalizer
    /// over <c>(x, y, seed)</c>, the same construction as <see cref="WaterField"/>'s
    /// noise, so the zone rule is seed-reproducible (§3). Kept separate from the
    /// water hash on purpose: re-pinning water must never silently move the zones.
    /// </summary>
    private static double ZoneNoise01(int x, int y, int seed)
    {
        var h = unchecked(
            (ulong)(uint)x * 0x9E3779B97F4A7C15UL ^
            (ulong)(uint)y * 0xC2B2AE3D27D4EB4FUL ^
            (ulong)(uint)seed * 0x165667B19E3779F9UL);

        h = Mix64(h);
        return (h >> 11) * (1.0 / 9007199254740992.0);
    }

    private static ulong Mix64(ulong z)
    {
        unchecked
        {
            z += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }

    private static List<TileCoord> BuildSpawnPoints(TileGrid tiles, MapBounds bounds)
    {
        var spawns = new List<TileCoord>();
        var center = new TileCoord(0, 0);
        if (IsWalkable(tiles[center]))
            spawns.Add(center);

        for (var radius = 1; radius <= Math.Max(bounds.Width, bounds.Height) && spawns.Count < 8; radius++)
        {
            for (var y = -radius; y <= radius; y++)
            {
                for (var x = -radius; x <= radius; x++)
                {
                    if (Math.Max(Math.Abs(x), Math.Abs(y)) != radius)
                        continue;
                    var tile = new TileCoord(x, y);
                    if (!bounds.Contains(tile))
                        continue;
                    if (IsWalkable(tiles[tile]) && !spawns.Contains(tile))
                        spawns.Add(tile);
                }
            }
        }

        return spawns;
    }

    /// <summary>
    /// Hashes the generator SPEC, not its output. A deterministic function's
    /// identity is its inputs, so <c>SHA256(MapId | GeneratorVersion | seed |
    /// size | generation params)</c> identifies the world in a few dozen bytes —
    /// where hashing the tiles would need gigabytes of text at 32000×32000.
    /// The same spec string is hashed for the same inputs, so the value is
    /// stable across processes and machines.
    /// </summary>
    private static string ComputeSignature(MapOptions options, MapGenerationOptions generation)
    {
        var spec = new StringBuilder()
            .Append("MapGenerator|").Append(GeneratorVersion).Append('|')
            .Append(options.MapId).Append('|')
            .Append(options.Version).Append('|')
            .Append(options.Seed).Append('|')
            .Append(options.Width).Append('|')
            .Append(options.Height).Append('|')
            .Append(options.TileSize.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(generation.RoadSpacing).Append('|')
            .Append(generation.BlockPadding).Append('|')
            .Append(generation.WaterFraction.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(generation.MinLotTiles).Append('|')
            .Append(generation.ZoneCellSize).Append('|')
            .Append(generation.ParkPercent).Append('|')
            .Append(generation.CommercialPercent).Append('|')
            .Append(generation.CivicPercent).Append('|')
            .Append(generation.EducationPercent).Append('|')
            .Append(generation.MixedPercent).Append('|')
            .Append(generation.ResidentialPercent).Append('|')
            .Append(generation.IndustrialPercent).Append('|')
            .Append(generation.WildernessPercent).Append('|')
            .Append(generation.RingJitter.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(generation.CoreRadius.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(generation.ResidentialRadius.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(generation.IndustrialRadius.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(generation.IndustrialSpacingMultiplier).Append('|')
            .Append(generation.ArterialCount).Append('|')
            .Append(generation.CollectorRings).Append('|')
            .Append(generation.OuterAnchorCount).Append('|')
            .Append(generation.LaneWaterPenalty.ToString("R", CultureInfo.InvariantCulture));

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(spec.ToString())));
    }

    private static bool IsWalkable(TileFlags flags) =>
        (flags & (TileFlags.Water | TileFlags.Occupied | TileFlags.Reserved)) == 0 &&
        (flags & (TileFlags.Land | TileFlags.Road)) != 0;

    private static int Mod(int value, int modulus)
    {
        var result = value % modulus;
        return result < 0 ? result + modulus : result;
    }
}
