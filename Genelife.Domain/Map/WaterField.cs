namespace Genelife.Map;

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
/// Part 1.3).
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
///
/// <para>
/// This type lives outside <see cref="MapGenerator"/> so the pinned classifier
/// pass (<c>TerrainClassifyPass</c>) and the generator share one water predicate
/// by construction. It is internal: it is a generator detail, not part of the
/// world's public contract.
/// </para>
/// </summary>
internal readonly struct WaterField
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

    private static int Mod(int value, int modulus)
    {
        var result = value % modulus;
        return result < 0 ? result + modulus : result;
    }
}