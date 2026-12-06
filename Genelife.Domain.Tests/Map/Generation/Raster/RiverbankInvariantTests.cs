using Genelife.Map;
using Genelife.Map.Generation.Raster;

namespace Genelife.UnitTests.Map.Generation.Raster;

/// <summary>
/// The four riverbank invariants must each be a real assertion, not a comment.
/// Every test here builds a mask that violates one invariant and proves the
/// checker reports it; the matching "holds" test proves the checker is not
/// vacuously red.
/// </summary>
public class RiverbankInvariantTests
{
    private static RasterMask Mask(int width = 32, int height = 32) =>
        new(new MapBounds(0, 0, width - 1, height - 1));

    private static void Fill(RasterMask mask, int x, int y, int w, int h, RasterWater water, int riverId = 0)
    {
        for (var yy = y; yy < y + h; yy++)
        for (var xx = x; xx < x + w; xx++)
            mask.Set(xx, yy, water, riverId);
    }

    private static RiverPolyline HorizontalRiver(int riverId, int x0, int x1, int y, double width = 3) =>
        new(riverId, new[]
        {
            new RiverPoint(x0 + 0.5, y + 0.5, width),
            new RiverPoint(x1 + 0.5, y + 0.5, width)
        });

    // ── invariant 1: continuity ─────────────────────────────────────────────

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Continuity_holds_for_one_connected_river()
    {
        var mask = Mask();
        Fill(mask, 4, 10, 8, 3, RasterWater.River, riverId: 1);

        Assert.Empty(RiverbankInvariants.CheckContinuity(mask));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Continuity_fails_when_a_river_is_split_in_two()
    {
        var mask = Mask();
        Fill(mask, 2, 10, 4, 3, RasterWater.River, riverId: 1);
        Fill(mask, 18, 10, 4, 3, RasterWater.River, riverId: 1);

        var violations = RiverbankInvariants.CheckContinuity(mask);

        Assert.Single(violations);
        Assert.Equal("continuity", violations[0].Invariant);
        Assert.Contains("river 1", violations[0].Detail);
    }

    // ── invariant 2: minimum width ──────────────────────────────────────────

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Minimum_width_holds_for_a_three_tile_band()
    {
        var mask = Mask();
        Fill(mask, 2, 10, 20, 3, RasterWater.River, riverId: 1);
        var river = HorizontalRiver(1, 2, 21, 11);

        Assert.Empty(RiverbankInvariants.CheckMinimumWidth(mask, new[] { river }));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Minimum_width_fails_when_a_river_section_is_two_tiles_wide()
    {
        var mask = Mask();
        Fill(mask, 2, 10, 20, 2, RasterWater.River, riverId: 1);
        var river = HorizontalRiver(1, 2, 21, 10);

        var violations = RiverbankInvariants.CheckMinimumWidth(mask, new[] { river });

        Assert.NotEmpty(violations);
        Assert.Equal("minimum-width", violations[0].Invariant);
    }

    // ── invariant 3: no orphan water ────────────────────────────────────────

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void No_orphan_water_holds_for_a_normal_river()
    {
        var mask = Mask();
        Fill(mask, 2, 10, 20, 3, RasterWater.River, riverId: 1);

        Assert.Empty(RiverbankInvariants.CheckNoOrphanWater(mask));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void No_orphan_water_fails_for_a_two_tile_speck()
    {
        var mask = Mask();
        Fill(mask, 10, 10, 2, 1, RasterWater.River, riverId: 1);

        var violations = RiverbankInvariants.CheckNoOrphanWater(mask);

        Assert.Single(violations);
        Assert.Equal("no-orphan-water", violations[0].Invariant);
    }

    // ── invariant 4: small features exempt ──────────────────────────────────

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Small_features_are_exempt_when_they_are_untouched()
    {
        var before = Mask();
        var after = Mask();
        Fill(before, 10, 10, 2, 2, RasterWater.Lake);
        Fill(after, 10, 10, 2, 2, RasterWater.Lake);

        Assert.Empty(RiverbankInvariants.CheckSmallFeaturesExempt(before, after));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Small_features_exempt_fails_when_a_pond_is_eroded()
    {
        var before = Mask();
        var after = Mask();
        Fill(before, 10, 10, 2, 2, RasterWater.Lake);
        Fill(after, 10, 10, 2, 1, RasterWater.Lake);

        var violations = RiverbankInvariants.CheckSmallFeaturesExempt(before, after);

        Assert.Single(violations);
        Assert.Equal("small-features-exempt", violations[0].Invariant);
    }
}
