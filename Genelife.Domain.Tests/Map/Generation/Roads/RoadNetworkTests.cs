using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Roads;
using RoadClass = Genelife.Map.Generation.Roads.RoadClass;

namespace Genelife.UnitTests.Map.Generation.Roads;

/// <summary>
/// The generated road network of pass 8, measured against <c>03-roads-rectilinear</c>: cardinal-only,
/// even widths, the 2-tile floor, the five junction invariants, the boulevard median rule and the
/// hierarchy the width classes exist to express. The world is built once at the product extent
/// (16 000²) and the invariants are measured on a 2048² window around the largest settlement, the same
/// way the measurement harness reports them.
/// </summary>
/// <para>
/// <b>Scenario, not fast loop.</b> Every test here solves the road network on the product extent
/// (<c>Extent = 16000</c>) — the world the client runs — and that is minutes of generation, so it is not
/// a unit test's work. Shrinking the extent would change the lattice and region structure asserted here.
/// </para>
[Trait("Category", "Scenario")]
public class RoadNetworkTests
{
    private const int Extent = 16000;
    private const int WindowSize = 2048;

    private static readonly PassContext Context =
        PassContext.ForRoadWorld(new MapOptions { Seed = 20261130, Width = Extent, Height = Extent });

    private static readonly RoadNetworkModel Roads = Context.Roads!;

    private static readonly RoadMask Window = Roads.Render(WindowAroundLargestSettlement());

    private static MapBounds WindowAroundLargestSettlement()
    {
        var world = Roads.Bounds;
        var s = Context.Settlements!.Settlements[0];
        var half = WindowSize / 2;
        var minX = Math.Clamp(s.X - half, world.MinX, world.MaxX - WindowSize + 1);
        var minY = Math.Clamp(s.Y - half, world.MinY, world.MaxY - WindowSize + 1);
        return new MapBounds(minX, minY, minX + WindowSize - 1, minY + WindowSize - 1);
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void The_world_has_a_real_hierarchical_network()
    {
        Assert.True(Roads.Bands.Count > 0, "the generator produced no roads");
        Assert.True(Roads.Junctions.Count > 0, "the generator produced no junctions");

        var classes = Roads.Bands.Select(b => b.Class).Distinct().ToArray();
        Assert.Contains(RoadClass.Local, classes);
        Assert.Contains(RoadClass.Arterial, classes);
        Assert.Contains(RoadClass.Boulevard, classes);
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Every_band_is_cardinal_even_and_at_least_two_tiles_wide()
    {
        foreach (var band in Roads.Bands)
        {
            Assert.Equal(RoadWidths.Of(band.Class), band.Width);
            Assert.True(band.Width % 2 == 0, $"{band.Class} has odd width {band.Width}");
            Assert.True(band.Width >= RoadWidths.MinimumTiles, $"{band.Class} is narrower than the 2-tile floor");
            Assert.True(
                band.Orientation is RoadOrientation.Horizontal or RoadOrientation.Vertical,
                "a band spans exactly one axis (§2.1)");
        }
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Every_graph_edge_is_cardinal()
    {
        foreach (var edge in Roads.Graph.Edges)
        {
            var a = Roads.Graph.Nodes[edge.A];
            var b = Roads.Graph.Nodes[edge.B];
            Assert.True(a.X == b.X || a.Y == b.Y, $"edge {edge.A}->{edge.B} is not cardinal");
        }
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void W1_the_window_is_dominated_by_one_component_and_has_no_tiny_fragments()
    {
        var sizes = RoadValidation.ComponentSizes(Window);
        Assert.NotEmpty(sizes);

        var total = Window.RoadTileCount();
        Assert.True(sizes[0] >= 0.9 * total, $"largest component is only {100.0 * sizes[0] / total:F1} % of the window");

        // Every other component is a legitimate feature — a boulevard carriageway or a lane in a
        // separate settlement — never a one-tile fragment.
        foreach (var size in sizes.Skip(1))
            Assert.True(size >= RoadWidths.MinimumTiles * 4, $"a fragment of {size} tiles looks like a bug");
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void W2_no_road_tile_lacks_an_all_road_2x2()
    {
        Assert.Equal(0, RoadValidation.TilesWithout2x2(Window));
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void W3_there_are_no_pinhole_voids()
    {
        // Enclosed voids are city blocks and boulevard medians; a pinhole is a rendering defect.
        foreach (var v in RoadValidation.EnclosedVoids(Window))
            Assert.True(v.Area >= 16, $"a {v.Width}x{v.Height} void at ({v.MinX},{v.MinY}) is a hole, not a block");
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void W4_no_cut_plane_of_width_one()
    {
        Assert.Equal(0, RoadValidation.ThroatCuts(Window));
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void W5_every_junction_box_is_an_exact_rectangle()
    {
        Assert.True(RoadValidation.JunctionWidthsConsistent(Roads.Junctions));

        // Only the boxes inside the measured window (the model's junction list spans the whole world).
        var boxes = Roads.Junctions
            .Where(j => Window.Bounds.Contains(new TileCoord(j.MinX, j.MinY))
                        && Window.Bounds.Contains(new TileCoord(j.MaxX, j.MaxY)))
            .ToArray();

        Assert.NotEmpty(boxes);
        Assert.Empty(RoadValidation.NonRectangularJunctions(Window, boxes));
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void The_width_hierarchy_is_monotone_and_confined_to_settled_land()
    {
        // Hierarchy is the DISTRIBUTION OF LENGTHS, not a per-window tile count. The old assertion
        // compared tile areas inside one window, which only the pre-hierarchy three-lattice shape
        // could satisfy (every lattice was present in every window at every class). Measured over the
        // whole network instead: each class is FEWER bands and LONGER bands than the class below it —
        // locals the most and the shortest, highways the fewest and the longest.
        var ladder = new[] { RoadClass.Local, RoadClass.Collector, RoadClass.Arterial, RoadClass.Boulevard, RoadClass.Highway };
        var counts = ladder.Select(c => Roads.Bands.Count(b => b.Class == c)).ToArray();
        var means = ladder
            .Select(c => Roads.Bands.Where(b => b.Class == c).Select(b => (double)b.Length).DefaultIfEmpty(0).Average())
            .ToArray();

        Assert.True(counts[0] > 0 && counts[1] > 0 && counts[2] > 0, "the network must carry locals, collectors and arterials");
        for (var i = 1; i < ladder.Length; i++)
        {
            Assert.True(counts[i] <= counts[i - 1],
                $"{ladder[i]} has {counts[i]} bands, not fewer than {ladder[i - 1]} ({counts[i - 1]})");
            Assert.True(means[i] > means[i - 1],
                $"{ladder[i]} mean length {means[i]:F0} is not longer than {ladder[i - 1]} ({means[i - 1]:F0})");
        }

        Assert.True(counts[0] > counts[1] && counts[1] > counts[2],
            "locals, collectors and arterials must be strictly fewer as the class rises");

        var inside = 0;
        var sampled = 0;
        for (var y = Window.Bounds.MinY; y <= Window.Bounds.MaxY; y += 4)
        {
            for (var x = Window.Bounds.MinX; x <= Window.Bounds.MaxX; x += 4)
            {
                if (!Window.IsRoad(x, y))
                    continue;
                sampled++;
                if (Genelife.Map.Generation.Zoning.Zones.IsUrban(Context.LandUse!.ClassifyAt(x, y)))
                    inside++;
            }
        }

        Assert.True(sampled > 0);
        Assert.True(inside >= 0.8 * sampled, $"only {100.0 * inside / sampled:F1} % of road tiles are on settled land");
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void The_window_coverage_is_urban_not_a_hamlet_grid()
    {
        var share = 100.0 * Window.RoadTileCount() / Window.Bounds.Area;
        Assert.InRange(share, 8.0, 30.0);
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void A_boulevard_median_is_non_road_except_inside_a_junction_box()
    {
        var boulevard = Roads.Bands.First(b => b.HasMedian);
        var median = boulevard.MedianBand();

        for (var y = median.MinY; y <= median.MaxY; y++)
        {
            for (var x = median.MinX; x <= median.MaxX; x++)
            {
                var inJunction = Roads.Junctions.Any(j => j.Contains(x, y));
                var isRoad = Roads.IsRoadAt(x, y);

                if (inJunction)
                    Assert.True(isRoad, $"median tile ({x},{y}) inside a junction box must be reopened (§5)");
                else if (IsInsideOnlyTheBoulevard(x, y, boulevard))
                    Assert.False(isRoad, $"median tile ({x},{y}) outside a junction must be non-road (§5)");
            }
        }
    }

    private static bool IsInsideOnlyTheBoulevard(int x, int y, RoadBand boulevard)
    {
        foreach (var other in Roads.Bands)
        {
            if (other.Orientation != boulevard.Orientation && other.Contains(x, y))
                return false;
        }

        return true;
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Building_the_same_world_twice_produces_the_same_network()
    {
        var again = PassContext.ForRoadWorld(new MapOptions { Seed = 20261130, Width = Extent, Height = Extent });

        Assert.Equal(Roads.Bands.Count, again.Roads!.Bands.Count);
        Assert.Equal(Roads.Junctions.Count, again.Roads.Junctions.Count);
        for (var i = 0; i < Roads.Bands.Count; i++)
            Assert.Equal(Roads.Bands[i], again.Roads.Bands[i]);
    }
}
