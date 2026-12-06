using Genelife.Map;

namespace Genelife.UnitTests.Map;

/// <summary>
/// The tiered road network of <c>docs/archive/road-network-zoning.md</c> §6.2-6.4.
/// These pin the properties the card's acceptance criteria name: the four region
/// classes are all expressible and produce different structure, the residential
/// band keeps the historic lattice exactly, nature has no lattice at all, the
/// industrial band uses a coarser one, and the same seed reproduces the same
/// segments (a determinism assertion, not an inspection).
/// </summary>
public class TieredRoadNetworkTests
{
    private static GeneratedMap Generate(int seed, int size) =>
        new MapGenerator().Generate(new MapOptions { Seed = seed, Width = size, Height = size });

    private static int Mod(int value, int modulus)
    {
        var r = value % modulus;
        return r < 0 ? r + modulus : r;
    }

    /// <summary>Find a 64×64 window whose every tile satisfies <paramref name="predicate"/>.</summary>
    private static bool TryFindWindow(GeneratedMap map, Func<int, int, bool> predicate, out (int X, int Y) origin)
    {
        const int win = 64;
        var bounds = map.Options.Bounds;
        for (var gy = bounds.MinY; gy + win <= bounds.MaxY; gy += win)
        {
            for (var gx = bounds.MinX; gx + win <= bounds.MaxX; gx += win)
            {
                var ok = true;
                for (var y = gy; y < gy + win && ok; y++)
                for (var x = gx; x < gx + win && ok; x++)
                    ok = predicate(x, y);
                if (ok)
                {
                    origin = (gx, gy);
                    return true;
                }
            }
        }

        origin = default;
        return false;
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void All_four_road_regions_are_present()
    {
        var map = Generate(seed: 1, size: 4096);
        var net = map.RoadNetwork!;
        var bounds = map.Options.Bounds;

        var present = new HashSet<MapRegion>();
        for (var y = bounds.MinY; y <= bounds.MaxY; y += 16)
        for (var x = bounds.MinX; x <= bounds.MaxX; x += 16)
            present.Add(net.RegionAt(x, y));

        foreach (var region in Enum.GetValues<MapRegion>())
            Assert.Contains(region, present);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void All_segment_classes_are_present()
    {
        var map = Generate(seed: 1, size: 4096);
        var net = map.RoadNetwork!;

        Assert.NotEmpty(net.Segments);
        var classes = net.Segments.Select(s => s.Class).Distinct().ToHashSet();

        foreach (var cls in Enum.GetValues<RoadClass>())
            Assert.Contains(cls, classes);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Same_seed_produces_the_same_segments()
    {
        var first = Generate(seed: 3, size: 2048);
        var second = Generate(seed: 3, size: 2048);

        Assert.Equal(first.CanonicalSignature, second.CanonicalSignature);
        Assert.Equal(first.RoadNetwork!.Segments, second.RoadNetwork!.Segments);
        Assert.NotEmpty(first.RoadNetwork.Segments);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_different_seed_produces_different_segments()
    {
        var a = Generate(seed: 4, size: 2048).RoadNetwork!.Segments;
        var b = Generate(seed: 5, size: 2048).RoadNetwork!.Segments;

        Assert.NotEqual(a, b);
    }

    /// <summary>
    /// Acceptance 2: the residential band keeps the CURRENT lattice, byte for byte.
    /// In a segment-free residential window the terrain must equal the historic
    /// rule exactly — a road iff the tile is on the <c>RoadSpacing</c> lattice and
    /// not water, water only on the lattice, plain land everywhere else — so the
    /// RLE and the overview keep the regular structure they like.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Residential_band_keeps_the_historic_lattice()
    {
        var map = Generate(seed: 1, size: 4096);
        var net = map.RoadNetwork!;
        var spacing = Math.Max(4, map.RoadSpacing);

        Assert.True(
            TryFindWindow(map, (x, y) => net.RegionAt(x, y) == MapRegion.Residential && !net.IsSegmentRoad(x, y), out var origin),
            "expected a segment-free residential window");

        for (var y = origin.Y; y < origin.Y + 64; y++)
        for (var x = origin.X; x < origin.X + 64; x++)
        {
            var onLattice = Mod(x, spacing) == 0 || Mod(y, spacing) == 0;
            var flags = map.FlagsAt(new TileCoord(x, y));
            var isWater = (flags & TileFlags.Water) != 0;
            var isRoad = (flags & TileFlags.Road) != 0;

            Assert.False(isRoad && !onLattice, $"segment road inside residential at ({x},{y})");
            Assert.False(isWater && !onLattice, $"water off the lattice at ({x},{y})");
            Assert.True(onLattice == (isRoad || isWater), $"lattice mismatch at ({x},{y}): {flags}");
        }
    }

    /// <summary>
    /// Acceptance 1 (nature): the nature band has NO lattice, so every road tile in
    /// a nature window is a routed lane (a stored segment) — and the region's own
    /// lattice predicate is false there.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Nature_band_has_no_lattice_roads()
    {
        var map = Generate(seed: 1, size: 4096);
        var net = map.RoadNetwork!;

        Assert.True(
            TryFindWindow(map, (x, y) => net.RegionAt(x, y) == MapRegion.Nature, out var origin),
            "expected a nature window");

        for (var y = origin.Y; y < origin.Y + 64; y++)
        for (var x = origin.X; x < origin.X + 64; x++)
        {
            Assert.False(net.IsLatticeRoad(x, y), $"nature tile ({x},{y}) reports a lattice road");
            var isRoad = (map.FlagsAt(new TileCoord(x, y)) & TileFlags.Road) != 0;
            if (isRoad)
                Assert.True(net.IsSegmentRoad(x, y), $"nature road at ({x},{y}) is not a routed lane");
        }
    }

    /// <summary>Acceptance 1 (industrial): the industrial band's lattice is coarser
    /// than residential — a road iff on the industrial pitch (and not water), apart
    /// from the routing-driven links.</summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Industrial_band_uses_a_coarser_lattice()
    {
        var map = Generate(seed: 1, size: 4096);
        var net = map.RoadNetwork!;
        var pitch = net.IndustrialSpacing;

        Assert.True(pitch > Math.Max(4, map.RoadSpacing), "industrial pitch should be coarser than residential");

        Assert.True(
            TryFindWindow(map, (x, y) => net.RegionAt(x, y) == MapRegion.Industrial && !net.IsSegmentRoad(x, y), out var origin),
            "expected a segment-free industrial window");

        for (var y = origin.Y; y < origin.Y + 64; y++)
        for (var x = origin.X; x < origin.X + 64; x++)
        {
            var flags = map.FlagsAt(new TileCoord(x, y));
            if ((flags & TileFlags.Water) != 0)
                continue; // water is the historic predicate and beats the lattice

            var onLattice = Mod(x, pitch) == 0 || Mod(y, pitch) == 0;
            var isRoad = (flags & TileFlags.Road) != 0;
            Assert.True(onLattice == isRoad, $"industrial lattice mismatch at ({x},{y}): {flags}");
        }
    }
}
