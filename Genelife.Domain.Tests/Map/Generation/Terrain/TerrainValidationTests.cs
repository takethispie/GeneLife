using System.Collections.Concurrent;
using Genelife.Map;
using Genelife.Map.Generation.Terrain;

namespace Genelife.UnitTests.Map.Generation.Terrain;

/// <summary>
/// The measured credibility criteria of <c>01-terrain-and-climate/README.md</c> §11,
/// evaluated at the product extent (16 km). The report is the terrain proving it is
/// credible, so the test runs on the real size rather than a toy world.
///
/// <para>
/// The land-fraction target (0.45) is <b>withdrawn</b> — the world is inland, so land
/// is 100 % by construction and no sea-level quantile exists. That row is asserted
/// only as "there is no ocean".
/// </para>
/// </summary>
/// <para>
/// <b>Scenario, not fast loop.</b> The terrain model is built and validated at
/// <c>ProductExtent = 16000</c> — the world the game ships — which is minutes of generation since it
/// became eager (PR #339). Shrinking it would change the quantiles and land fractions asserted here.
/// </para>
[Trait("Category", "Scenario")]
public class TerrainValidationTests
{
    private const int ProductExtent = 16000;

    // The §11 rows are measured on the product world (256 km²). Building one is a few
    // seconds, so each seed's report is built once and shared across the tests below.
    private static readonly ConcurrentDictionary<int, TerrainReport> Reports = new();

    private static TerrainReport ReportFor(int seed) => Reports.GetOrAdd(seed, s =>
        TerrainValidation.Measure(TerrainModelBuilder.Build(
            new MapOptions { Seed = s, Width = ProductExtent, Height = ProductExtent })));

    private static TerrainReport Report => ReportFor(20261130);

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void There_is_no_ocean_land_is_the_whole_world()
    {
        // The withdrawn criterion, restated as the ruling it became: no sea.
        Assert.True(Report.WaterFraction < 0.05, $"water covers {Report.WaterFraction:P1} of the world");
        Assert.True(Report.LandFraction > 0.95);
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Highest_point_is_within_the_credible_band()
    {
        Assert.InRange(Report.HighestPointMetres, 1200, 2200);
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Lake_cover_is_between_one_and_four_percent_of_land()
    {
        Assert.InRange(Report.LakeCoverPercent, 1.0, 4.0);
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void The_river_network_matches_the_stated_drainage_density()
    {
        // §11: "300–900 headwaters (1 024 km²) ±25 %". The world is 256 km², so the
        // count is reported normalised to 1024 km² and the band is the stated ±25 %.
        Assert.InRange(Report.HeadwatersPer1024Km2, 225, 1125);
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void River_width_stays_inside_the_hard_bounds()
    {
        Assert.InRange(Report.MinRiverWidthTiles, 3, 200);
        Assert.InRange(Report.MaxRiverWidthTiles, 3, 200);
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void The_flow_graph_is_an_acyclic_forest()
    {
        Assert.True(Report.FlowGraphIsForest);
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Every_water_body_has_one_spill_or_is_endorheic()
    {
        // §11: "Lakes | exactly 1 outlet, or endorheic | hard". §5.3 calls the alternative the
        // "half-outlet artefact", so a lake draining at two or more separated points is a hard
        // failure, not a note. This asserts the invariant directly: the three buckets summing to
        // the total is a bookkeeping check that stays green even when the invariant is broken.
        Assert.Equal(0, Report.LakesWithManyOutlets);
        Assert.True(Report.EndorheicLakes > 0, "no deliberate endorheic basin was generated");
        Assert.True(
            Report.LakesWithOneOutlet + Report.EndorheicLakes + Report.LakesWithManyOutlets == Report.Lakes,
            "every lake must be classified");
        Assert.True(Report.LakesWithOneOutlet > 0);
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void No_land_biome_dominates_and_no_present_biome_is_invisible()
    {
        // §11's biome-area row, amended 2026-11-30 (PO ruling t_a4781f81 point 3): the floor is
        // measured over PRESENT (emitted) biomes only. A biome §8.3 merged away, or one the
        // classifier never emitted, reads 0 % and is not an invisible biome. MinBiome is still
        // reported (the over-all-declared minimum), so the merged-away set stays visible.
        Assert.True(Report.MaxBiomeSharePercent <= 35.0, $"{Report.MaxBiome} is {Report.MaxBiomeSharePercent:F1} %");
        Assert.True(
            Report.MinPresentBiomeSharePercent >= 0.5,
            $"{Report.MinPresentBiome} is {Report.MinPresentBiomeSharePercent:F2} % of land — a PRESENT biome below the floor");
    }

    [Theory(Timeout = TestTimeouts.Scenario)]
    [InlineData(20261130)]  // the canonical seed — passed before the amendment too
    [InlineData(2)]
    [InlineData(12345)]     // failed on all-declared biomes before the amendment (absent reads 0 %)
    [InlineData(20261231)]
    public void Every_present_biome_clears_the_half_percent_floor(int seed)
    {
        // The seeds the PO ruling names for the amended biome-area row. The pre-amendment row
        // measured every declared biome, so a biome the world simply does not contain read 0 %
        // and the row failed on a world behaving as designed. The amended row measures only the
        // biomes the classifier emits; the merged-away ids are reported for visibility.
        var report = ReportFor(seed);

        Assert.True(report.MaxBiomeSharePercent <= 35.0,
            $"seed {seed}: {report.MaxBiome} is {report.MaxBiomeSharePercent:F1} % of land");
        Assert.True(report.MinPresentBiomeSharePercent >= 0.5,
            $"seed {seed}: {report.MinPresentBiome} is {report.MinPresentBiomeSharePercent:F3} % of land — a PRESENT " +
            $"biome below the floor; §8.3 merged away [{string.Join(",", report.MergedAwayBiomes)}]");
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void The_floor_row_reports_the_biomes_the_cleanup_merged_away()
    {
        // "Keep reporting the merged-away biome ids so the behaviour is visible rather than silent."
        // §8.3 folds a below-floor biome into a neighbour; on seed 999 that is Alpine. The report must
        // name it — and every declared land biome must still appear in BiomeShares (a merged-away one
        // reads 0 %), so the decomposition is never silently dropped from the output.
        var report = ReportFor(999);

        Assert.NotEmpty(report.MergedAwayBiomes);
        foreach (var name in report.MergedAwayBiomes)
        {
            Assert.Contains(name, BiomeIds.Land.Select(b => b.ToString()));
            Assert.Contains(name, report.BiomeShares.Keys);
            Assert.Equal(0.0, report.BiomeShares[name]);
        }

        Assert.Equal(BiomeIds.Land.Length, report.BiomeShares.Count);
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Speckle_is_measured_against_its_budget_with_the_islands_called_out()
    {
        // §11's speckle row, amended 2026-11-30 (PO ruling t_a4781f81 point 2): the row now names the
        // metric the S8 cleanup is responsible for — a component is counted when its isolation is NOT
        // attributable to water. Measured literally over land the world exceeds the budget, and most of
        // what it counts is not speckle: a drainage network cuts land into water-isolated islands, and a
        // land piece whose only 4-neighbours are water would still be water-isolated whatever biome it
        // became — reclassification cannot merge it. So the report keeps all three numbers
        // (literal, islands, cleanup-attributable) and this asserts the cleanup-attributable one against
        // the existing budget. It is a real assertion, not a pass by construction: with the S8 cleanup
        // defeated the cleanup-attributable count rises from 4 to 362 on this seed.
        Assert.True(
            Report.MaxBiomeComponentsExcludingIslands <= Report.SpeckleBudget,
            $"the S8 cleanup left {Report.MaxBiomeComponentsExcludingIslands} non-island components vs a budget of {Report.SpeckleBudget}");
        Assert.True(
            Report.MaxBiomeComponentsExcludingIslands <= Report.MaxBiomeComponents,
            "the non-island count cannot exceed the literal count");
        Assert.True(
            Report.MaxBiomeIslandComponents <= Report.MaxBiomeComponents,
            "the water-isolated island count cannot exceed the literal count");
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void The_palette_keeps_its_normal_vision_separation_floor()
    {
        Assert.True(Report.MinPairwiseDeltaE >= 10.0, $"closest pair {Report.MinDeltaEPair} is ΔE {Report.MinPairwiseDeltaE:F1}");
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Greyscale_water_row_holds_at_the_coarse_tier()
    {
        // §11's greyscale row, amended 2026-11-30 (PO ruling t_a4781f81 point 1, option A).
        //
        // As written the row read "water L* < 45, land L* > 45" and was marked hard. The land
        // half was unsatisfiable and contradicted §8.2 of the same document: §8.2 gives the
        // ground band as 35–88, and §8.1 lists three land roles below 45 (forest 35.1,
        // marsh 36.9, mud 33.9). The row is replaced by the value ladder's real invariant.
        //
        // §8.2's own invariant — "water is always darker than the land it touches" — is what the
        // amendment adopts, but its per-contact form is NOT true at the tier this test measures.
        // This test runs on the coarse TerrainModel (passes 1–5), and that model has no §8.4
        // ecotone pass: water_shallow (L* 40.1) sits directly against forest (L* 35.1) at 6,951
        // contacts on the canonical seed, and every one of the 12 canonical seeds fails
        // (worst waterL − landL = +5.0). The per-contact claim is therefore owned by the
        // render/visual gate (§11, below), where the §8.4 wet-sand ecotone exists — not by a
        // coarse-model self-assertion.
        //
        // What the palette does guarantee, and what this asserts at the coarse tier:
        //   1. the water half of the global band — lightest water role L* < 45 (water_shallow 40.1);
        //   2. water reads darker than the §8.4 shore band it meets — the wet-sand ecotone role
        //      (TerrainPalette.Sand, L* 88.0) that §8.4 inserts between water and land.
        Assert.True(Report.LightestWaterL < 45.0,
            $"lightest water L* is {Report.LightestWaterL:F1} — the §11 water half (L* < 45) is broken");

        var shore = TerrainPalette.Sand;
        Assert.True(Report.LightestWaterL < shore.L,
            $"lightest water L* {Report.LightestWaterL:F1} is not darker than the §8.4 shore role " +
            $"{shore.Name} L* {shore.L:F1} — the adopted adjacency invariant is broken");
    }
}
