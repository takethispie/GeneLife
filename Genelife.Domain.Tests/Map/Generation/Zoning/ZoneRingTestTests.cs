using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Settlement;
using Genelife.Map.Generation.Zoning;
using SettlementRecord = Genelife.Map.Generation.Settlement.Settlement;

namespace Genelife.UnitTests.Map.Generation.Zoning;

/// <summary>
/// The §14 "ring test" of
/// <c>docs/archive/world-generation/02-settlements-and-zoning/README.md</c>, asserted rather than
/// described: "the rings are gone" is a gate, not a claim. One zoned world is built at the product
/// extent and measured once for the whole class.
/// <para>
/// <b>Scenario, not fast loop.</b> It builds the product extent (16,000²) and its assertions are §14.1
/// <i>design targets</i> ("mean radial entropy &gt; 0.45", "no more than 8 of 24 radii below 0.30"), not
/// invariants: a target is a balance question, and a balance question belongs in the Scenario tier.
/// Shrinking the extent would change the settlement geometry the targets are measured on.
/// </para>
/// </summary>
[Trait("Category", "Scenario")]
public class ZoneRingTestTests
{
    private const int Extent = 16000;
    private const int Seed = 20261130;

    private static readonly Lazy<(LandUseModel Model, ZoneReport Report)> World = new(() =>
    {
        var context = PassContext.ForZonedWorld(new MapOptions { Seed = Seed, Width = Extent, Height = Extent });
        var model = context.LandUse!;
        return (model, ZoneValidation.Measure(model));
    });

    private static LandUseModel Model => World.Value.Model;
    private static ZoneReport Report => World.Value.Report;

    // ── §14.1 radial entropy ─────────────────────────────────────────────────

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Radial_class_entropy_clears_the_ring_threshold()
    {
        // §14.1: "Target: mean > 0.45, and no more than 8 of 24 radii below 0.30."
        Assert.True(Report.MeanRadialEntropy > 0.45,
            $"mean radial entropy {Report.MeanRadialEntropy:F3} must exceed 0.45.");
        Assert.True(Report.WorstLowEntropyRadii <= 8,
            $"the worst settlement has {Report.WorstLowEntropyRadii}/24 low-entropy radii; §14.1 allows 8.");
        Assert.Equal(0, Report.FailingSettlements);
        Assert.True(Report.SettlementsMeasured >= 7, "the ring test must actually run on the towns and the city.");
    }

    // ── §14.2 anisotropy ─────────────────────────────────────────────────────

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Residential_and_industrial_districts_are_wedges_not_rings()
    {
        // §14.2: "at least 40 % of the area of RES-*, IND-* and PORT in districts with axis ratio > 1.6."
        Assert.True(Report.AnisotropicAreaFraction >= 0.40,
            $"only {Report.AnisotropicAreaFraction * 100:F1} % of tracked-class area is in a wedge-shaped district.");
        Assert.True(Report.TrackedDistricts > 0, "the anisotropy test found no districts to measure.");
    }

    // ── §14.3 multiple occupancy ─────────────────────────────────────────────

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void A_class_can_appear_twice_in_one_city()
    {
        // §14.3: Harris-Ullman's multiple nuclei — "IND-H appearing exactly once, opposite the COR, in
        // every city, is a ring system in disguise." Several urban classes must occupy two or more
        // disjoint districts in the city.
        Assert.True(Report.ClassesWithTwoOrMoreDistricts >= 2,
            $"only {Report.ClassesWithTwoOrMoreDistricts} urban classes occupy two or more disjoint districts in the city.");
    }

    // ── §14.4 boundary fractal dimension ─────────────────────────────────────

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void The_urban_edge_is_neither_a_blob_nor_confetti()
    {
        // §14.4: box counting at 4/8/16/32 tiles, measured on the continuous urban mask. "Below 1.15
        // means watercolour blob; above 1.6 means confetti."
        Assert.InRange(Report.BoundaryFractalDimension, 1.15, 1.6);
    }

    // ── §14.5 coincident boundaries ──────────────────────────────────────────

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void No_two_classes_share_a_boundary_pipeline()
    {
        // §14.5: "Three or more classes sharing the same boundary pipeline (overlap > 0.6) means a shared
        // noise field — a bug per §2."
        Assert.Equal(0, Report.PairsOverThreshold);
        Assert.True(Report.MaxCoincidentBoundaryJaccard < 0.6,
            $"max pairwise boundary Jaccard {Report.MaxCoincidentBoundaryJaccard:F3} on {Report.MaxCoincidentPair}.");
    }

    // ── §13 sanity: the map is places in a landscape ─────────────────────────

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Most_of_the_map_is_unclaimed_country()
    {
        // §13: "Expected 'empty' nature fraction of the map 55-70 %"; "if a generated map has less than
        // ~50 % unclaimed nature at 16 k ... the map will read as one continuous stain."
        Assert.InRange(Report.NatureFraction, 0.50, 0.75);
    }

    // ── the "before": the study's own ring generator scores near zero ────────

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void The_concentric_ring_generator_fails_the_same_metric()
    {
        // §2's nested-threshold classifier — the thing the complaint is about — measured the same way.
        var (mean, worstLow) = ZoneValidation.RingBaseline(Model.Siting);
        Assert.True(mean < 0.45, $"the ring baseline must fail the §14.1 target; it scored {mean:F3}.");
        Assert.True(worstLow > 8, $"the ring baseline should have many low-entropy radii; it had {worstLow}/24.");
    }

    // ── the structural property: independent fields, resolved by argmax ──────

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void The_argmax_picks_the_best_class_of_the_candidate_set()
    {
        // §2: zone(x,y) = argmax_c S_c(x,y). The candidate SET is swapped by the urban mask (§0), but
        // inside the set the winner must genuinely be the highest-scoring class — never a threshold on one
        // scalar.
        SettlementRecord city = LargestCity();
        var half = (int)city.Radius;

        for (var dy = -half; dy <= half; dy += 37)
        for (var dx = -half; dx <= half; dx += 37)
        {
            var x = city.X + dx;
            var y = city.Y + dy;
            if (!Model.Siting.Terrain.Grid.World.Contains(new TileCoord(x, y)))
                continue;

            var winner = Model.ClassifyPoint(x, y);
            var candidates = Model.CandidatesAt(x, y);

            Assert.Contains(winner, candidates);
            var winnerScore = Model.ClassScoreAt(winner, x, y);
            foreach (var c in candidates)
                Assert.True(
                    winnerScore >= Model.ClassScoreAt(c, x, y) - 1e-9,
                    $"{Zones.Name(winner)} beat {Zones.Name(c)} at ({x},{y}) with a lower score.");
        }
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void A_ring_of_one_radius_carries_several_classes()
    {
        // The crispest non-concentric proof: a single-distance classifier gives ONE class at every radius,
        // so its rings have < 2 distinct classes. The argmax world has several at most radii.
        SettlementRecord city = LargestCity();
        var multiClassRadii = 0;

        for (var i = 0; i < 24; i++)
        {
            var radius = city.Radius * (i + 1) / 24;
            var seen = new HashSet<Zone>();
            for (var a = 0; a < 128; a++)
            {
                var angle = Math.Tau * a / 128;
                var x = (int)Math.Round(city.X + Math.Cos(angle) * radius);
                var y = (int)Math.Round(city.Y + Math.Sin(angle) * radius);
                if (Model.Siting.Terrain.Grid.World.Contains(new TileCoord(x, y)))
                    seen.Add(Model.ClassifyAt(x, y));
            }

            if (seen.Count >= 2)
                multiClassRadii++;
        }

        Assert.True(multiClassRadii >= 16,
            $"only {multiClassRadii}/24 radii around the city carry two or more classes — that is a ring system.");
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Every_class_field_uses_its_own_noise_salt()
    {
        // §2: "seed_c differs per class ... if two class fields share a noise field, their boundaries will
        // coincide, and a set of coincident boundaries is a ring system wearing a disguise."
        var salts = Zones.All
            .Where(z => z != Zone.Nature)
            .Select(z => ZoneClassProfile.For(z).NoiseSalt)
            .ToArray();

        Assert.Equal(salts.Length, salts.Distinct().Count());
    }

    private static SettlementRecord LargestCity()
    {
        SettlementRecord? best = null;
        foreach (var s in Model.Siting.Settlements)
        {
            if (best is null || s.Radius > best.Radius)
                best = s;
        }

        return best!;
    }
}
