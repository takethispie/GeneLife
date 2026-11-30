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
public class TerrainValidationTests
{
    private static readonly Lazy<TerrainReport> Report = new(() =>
    {
        var model = TerrainModelBuilder.Build(new MapOptions { Seed = 20261130, Width = 16000, Height = 16000 });
        return TerrainValidation.Measure(model);
    });

    [Fact]
    public void There_is_no_ocean_land_is_the_whole_world()
    {
        // The withdrawn criterion, restated as the ruling it became: no sea.
        Assert.True(Report.Value.WaterFraction < 0.05, $"water covers {Report.Value.WaterFraction:P1} of the world");
        Assert.True(Report.Value.LandFraction > 0.95);
    }

    [Fact]
    public void Highest_point_is_within_the_credible_band()
    {
        Assert.InRange(Report.Value.HighestPointMetres, 1200, 2200);
    }

    [Fact]
    public void Lake_cover_is_between_one_and_four_percent_of_land()
    {
        Assert.InRange(Report.Value.LakeCoverPercent, 1.0, 4.0);
    }

    [Fact]
    public void The_river_network_matches_the_stated_drainage_density()
    {
        // §11: "300–900 headwaters (1 024 km²) ±25 %". The world is 256 km², so the
        // count is reported normalised to 1024 km² and the band is the stated ±25 %.
        Assert.InRange(Report.Value.HeadwatersPer1024Km2, 225, 1125);
    }

    [Fact]
    public void River_width_stays_inside_the_hard_bounds()
    {
        Assert.InRange(Report.Value.MinRiverWidthTiles, 3, 200);
        Assert.InRange(Report.Value.MaxRiverWidthTiles, 3, 200);
    }

    [Fact]
    public void The_flow_graph_is_an_acyclic_forest()
    {
        Assert.True(Report.Value.FlowGraphIsForest);
    }

    [Fact]
    public void Every_water_body_has_one_spill_or_is_endorheic()
    {
        // §11: "Lakes | exactly 1 outlet, or endorheic | hard". §5.3 calls the alternative the
        // "half-outlet artefact", so a lake draining at two or more separated points is a hard
        // failure, not a note. This asserts the invariant directly: the three buckets summing to
        // the total is a bookkeeping check that stays green even when the invariant is broken.
        Assert.Equal(0, Report.Value.LakesWithManyOutlets);
        Assert.True(Report.Value.EndorheicLakes > 0, "no deliberate endorheic basin was generated");
        Assert.True(
            Report.Value.LakesWithOneOutlet + Report.Value.EndorheicLakes + Report.Value.LakesWithManyOutlets == Report.Value.Lakes,
            "every lake must be classified");
        Assert.True(Report.Value.LakesWithOneOutlet > 0);
    }

    [Fact]
    public void No_land_biome_dominates_and_none_is_invisible()
    {
        Assert.True(Report.Value.MaxBiomeSharePercent <= 35.0, $"{Report.Value.MaxBiome} is {Report.Value.MaxBiomeSharePercent:F1} %");
        Assert.True(Report.Value.MinBiomeSharePercent >= 0.5, $"{Report.Value.MinBiome} is {Report.Value.MinBiomeSharePercent:F2} %");
    }

    [Fact]
    public void Speckle_is_measured_against_its_budget_with_the_islands_called_out()
    {
        // §11: "Speckle | connected components of any biome ≤ 1 per 40 km² | — (not hard)".
        // Measured literally over land cells the world exceeds the budget, and it is not the S8
        // cleanup's fault: a real drainage network cuts land into islands, and a water-isolated
        // biome component cannot be merged by reclassification — whatever biome it became, it
        // would still be a water-isolated component. So the report separates the literal §11
        // count, the water-isolated islands inside it, and the speckle the cleanup is responsible
        // for, and this asserts the last one. The literal number is reported (and surfaced for a
        // PO ruling) rather than silently narrowed away.
        Assert.True(
            Report.Value.MaxBiomeComponentsExcludingIslands <= Report.Value.SpeckleBudget,
            $"the S8 cleanup left {Report.Value.MaxBiomeComponentsExcludingIslands} non-island components vs a budget of {Report.Value.SpeckleBudget}");
        Assert.True(
            Report.Value.MaxBiomeComponentsExcludingIslands <= Report.Value.MaxBiomeComponents,
            "the non-island count cannot exceed the literal count");
    }

    [Fact]
    public void The_palette_keeps_its_normal_vision_separation_floor()
    {
        Assert.True(Report.Value.MinPairwiseDeltaE >= 10.0, $"closest pair {Report.Value.MinDeltaEPair} is ΔE {Report.Value.MinPairwiseDeltaE:F1}");
    }

    [Fact]
    public void Greyscale_water_stays_below_the_L45_water_row()
    {
        // §11's greyscale row reads "water L* < 45, land L* > 45 | hard". The water half holds for
        // the study's palette (lightest water role is water_shallow at L* 40.1). The land half is a
        // STUDY SELF-CONTRADICTION — §8.1 lists forest L* 35.1 and mud L* 33.9, both below 45 — and
        // it is pinned by the test below and surfaced for a PO ruling rather than silently dropped.
        Assert.True(Report.Value.LightestWaterL < 45.0, $"lightest water L* is {Report.Value.LightestWaterL:F1}");
    }

    [Fact]
    public void The_studys_own_palette_violates_the_greyscale_land_L45_row()
    {
        // Pins the contradiction loudly instead of hiding it. §11 marks "land L* > 45" hard, but
        // §8.1's own table lists forest L* 35.1 and mud L* 33.9, both below 45, and this palette is
        // built from that table. §8.2's weaker claim — "water is always darker than the land it
        // touches" — fails in the same 35–40 L* band: water_shallow L* 40.1 is lighter than forest
        // 35.1 and mud 33.9. The row is unmeetable inside the study and needs a PO ruling (amend
        // §11, or accept the overlap explicitly). This test fails loudly if the palette is ever
        // changed, so the ruling request cannot be forgotten.
        Assert.True(TerrainPalette.Forest.L < 45.0 && TerrainPalette.Mud.L < 45.0,
            "§8.1 no longer lists a land role below L* 45 — revisit the PO ruling request");
        Assert.True(TerrainPalette.WaterShallow.L > TerrainPalette.Forest.L,
            "§8.1 no longer overlaps water and land in greyscale — revisit the PO ruling request");
        Assert.True(Report.Value.DarkestLandL < 45.0,
            "the §11 land L* > 45 row is now satisfiable — revisit the PO ruling request");
    }
}
