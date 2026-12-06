using Genelife.Map;
using Genelife.Map.Generation.Roads;
using RoadClass = Genelife.Map.Generation.Roads.RoadClass;

namespace Genelife.UnitTests.Map.Generation.Roads;

/// <summary>
/// The five junction invariants of <c>03-roads-rectilinear</c> §2.2, asserted on hand-built masks and
/// each shown to FAIL on a deliberate violation. The deliberate-violation half is the point: an
/// invariant that has never been seen to fail is a claim, not a check.
///
/// <para>
/// W4 is the invariant that earns its keep. The offset-T mask below passes W1 (one component) and W2
/// (every tile in a 2×2) and has no void — and necks a 6 m street to one tile for one row. Only the
/// cut-plane scan sees it, which is why a connectivity check is not a substitute (§2.2, §4.3).
/// </para>
/// </summary>
public class RoadInvariantTests
{
    private static RoadMask Mask(int w, int h) => new(new MapBounds(0, 0, w - 1, h - 1));

    // ── W1 — single component ────────────────────────────────────────────────

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void W1_a_crossing_network_is_one_component()
    {
        var mask = Mask(24, 24);
        RoadMaskPainter.FillBand(mask, RoadBand.Between(4, 12, 20, 12, RoadClass.Local));
        RoadMaskPainter.FillBand(mask, RoadBand.Between(12, 4, 12, 20, RoadClass.Local));

        Assert.Equal(1, RoadValidation.ComponentCount(mask));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void W1_fails_on_two_disconnected_bands()
    {
        var mask = Mask(24, 24);
        RoadMaskPainter.FillBand(mask, RoadBand.Between(2, 6, 20, 6, RoadClass.Local));
        RoadMaskPainter.FillBand(mask, RoadBand.Between(2, 16, 20, 16, RoadClass.Local));

        Assert.Equal(2, RoadValidation.ComponentCount(mask));
    }

    // ── W2 — no 1-tile passage ───────────────────────────────────────────────

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void W2_a_two_wide_band_has_no_tile_without_a_2x2()
    {
        var mask = Mask(20, 20);
        RoadMaskPainter.FillBand(mask, RoadBand.Between(2, 10, 18, 10, RoadClass.Lane));

        Assert.Equal(0, RoadValidation.TilesWithout2x2(mask));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void W2_fails_on_a_one_tile_passage()
    {
        // A 2-wide road necked down to a single row for three tiles.
        var mask = Mask(20, 20);
        RoadMaskPainter.FillRect(mask, 2, 8, 17, 9, RoadClass.Lane);
        RoadMaskPainter.FillRect(mask, 8, 8, 9, 9, RoadClass.Lane);
        RoadMaskPainter.ClearRect(mask, 8, 9, 8, 9); // remove one half → a 1-wide throat

        Assert.True(RoadValidation.TilesWithout2x2(mask) > 0);
    }

    // ── W3 — no unintended enclosed void ─────────────────────────────────────

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void W3_a_ring_encloses_exactly_one_void()
    {
        var mask = Mask(30, 30);
        RoadMaskPainter.FillRect(mask, 5, 5, 24, 8, RoadClass.Local);   // top
        RoadMaskPainter.FillRect(mask, 5, 21, 24, 24, RoadClass.Local); // bottom
        RoadMaskPainter.FillRect(mask, 5, 5, 8, 24, RoadClass.Local);   // left
        RoadMaskPainter.FillRect(mask, 21, 5, 24, 24, RoadClass.Local); // right

        Assert.Single(RoadValidation.EnclosedVoids(mask));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void W3_fails_when_a_stray_hole_is_not_whitelisted()
    {
        var mask = Mask(30, 30);
        RoadMaskPainter.FillRect(mask, 4, 4, 25, 25, RoadClass.Local); // solid pavement
        RoadMaskPainter.ClearRect(mask, 13, 13, 16, 16);               // a 4x4 hole punched in it

        var voids = RoadValidation.EnclosedVoids(mask);
        Assert.Single(voids);
        Assert.Single(RoadValidation.StrayVoids(mask, []));

        // The same hole is legitimate when it is a whitelisted block (a city block, an intended void).
        Assert.Empty(RoadValidation.StrayVoids(mask, [voids[0]]));
    }

    // ── W4 — no cut plane of width 1 (the throat detector) ───────────────────

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void W4_a_proper_t_junction_has_no_throat()
    {
        var mask = Mask(28, 28);
        RoadMaskPainter.FillBand(mask, RoadBand.Between(3, 8, 22, 8, RoadClass.Local));   // crossbar, rows 5..10
        RoadMaskPainter.FillBand(mask, RoadBand.Between(12, 11, 12, 22, RoadClass.Lane)); // stem, both columns under the crossbar

        Assert.Equal(0, RoadValidation.ThroatCuts(mask));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void W4_fails_on_a_t_junction_whose_stem_is_offset_by_one_tile()
    {
        var mask = Mask(28, 28);
        RoadMaskPainter.FillBand(mask, RoadBand.Between(3, 8, 16, 8, RoadClass.Local));   // crossbar, cols 3..16
        RoadMaskPainter.FillBand(mask, RoadBand.Between(17, 11, 17, 20, RoadClass.Lane)); // stem, cols 16..17: one column short

        Assert.Equal(1, RoadValidation.ThroatCuts(mask));

        // The study's whole argument: every other metric says "fine".
        Assert.Equal(1, RoadValidation.ComponentCount(mask));
        Assert.Equal(0, RoadValidation.TilesWithout2x2(mask));
        Assert.Empty(RoadValidation.EnclosedVoids(mask));
    }

    // ── W5 — junction rectangularity ─────────────────────────────────────────

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void W5_an_exact_junction_box_is_rectangular()
    {
        var mask = Mask(24, 24);
        // A 12-wide collector crossing a 20-wide arterial: the box is exactly 12 x 20.
        var box = new JunctionBox(4, 4, 15, 23, RoadClass.Collector, RoadClass.Arterial);
        RoadMaskPainter.FillRect(mask, box.MinX, box.MinY, box.MaxX, box.MaxY, RoadClass.Arterial);

        Assert.Empty(RoadValidation.NonRectangularJunctions(mask, [box]));
        Assert.True(RoadValidation.JunctionWidthsConsistent([box]));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void W5_fails_on_a_notched_junction_footprint()
    {
        var mask = Mask(24, 24);
        // The box claims 12 x 20, but the vertical band is only 10 wide: a notched (L-shaped) junction.
        var box = new JunctionBox(4, 4, 15, 23, RoadClass.Collector, RoadClass.Arterial);
        RoadMaskPainter.FillRect(mask, 6, 4, 15, 23, RoadClass.Arterial); // left 2 columns missing

        var bad = RoadValidation.NonRectangularJunctions(mask, [box]);
        Assert.Single(bad);
    }

    // ── width table, parity and the 2-tile floor ─────────────────────────────

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Every_width_class_is_even_and_the_floor_is_two_tiles()
    {
        Assert.True(RoadWidths.AllEven());
        Assert.Equal(2, RoadWidths.Of(RoadClass.Lane));
        Assert.Equal(6, RoadWidths.Of(RoadClass.Local));
        Assert.Equal(12, RoadWidths.Of(RoadClass.Collector));
        Assert.Equal(20, RoadWidths.Of(RoadClass.Arterial));
        Assert.Equal(32, RoadWidths.Of(RoadClass.Boulevard));
        Assert.Equal(2, RoadWidths.MinimumTiles);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_band_width_always_equals_its_class_width()
    {
        foreach (var cls in new[] { RoadClass.Lane, RoadClass.Local, RoadClass.Collector, RoadClass.Arterial, RoadClass.Boulevard })
        {
            var horizontal = RoadBand.Between(3, 10, 30, 10, cls);
            var vertical = RoadBand.Between(10, 3, 10, 30, cls);

            Assert.Equal(RoadWidths.Of(cls), horizontal.Width);
            Assert.Equal(RoadWidths.Of(cls), vertical.Width);
            Assert.True(horizontal.Width >= RoadWidths.MinimumTiles);
        }
    }

    // ── cardinal-only, enforced at insert ────────────────────────────────────

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_diagonal_edge_is_rejected_at_insert_time()
    {
        var graph = new RoadGraph();
        var a = graph.AddNode(0, 0);
        var b = graph.AddNode(5, 5);

        Assert.Throws<ArgumentException>(() => graph.AddEdge(a, b, RoadClass.Local));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_diagonal_band_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => RoadBand.Between(0, 0, 5, 5, RoadClass.Local));
    }

    // ── §7 staircases ────────────────────────────────────────────────────────

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_staircase_is_cardinal_one_component_and_has_no_throat()
    {
        var bands = Staircase.Plan(4, 4, 44, 44, RoadClass.Lane, 2);
        var mask = Mask(64, 64);
        RoadMaskPainter.FillBands(mask, bands);

        Assert.True(bands.Count > 0);
        Assert.Equal(1, RoadValidation.ComponentCount(mask));
        Assert.Equal(0, RoadValidation.ThroatCuts(mask));
        Assert.Equal(0, RoadValidation.TilesWithout2x2(mask));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_staircase_of_a_wide_class_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => Staircase.Plan(0, 0, 40, 40, RoadClass.Arterial));
    }
}
