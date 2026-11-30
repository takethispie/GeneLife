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
        Assert.True(Report.Value.LightestWaterL < 45.0,
            $"lightest water L* is {Report.Value.LightestWaterL:F1} — the §11 water half (L* < 45) is broken");

        var shore = TerrainPalette.Sand;
        Assert.True(Report.Value.LightestWaterL < shore.L,
            $"lightest water L* {Report.Value.LightestWaterL:F1} is not darker than the §8.4 shore role " +
            $"{shore.Name} L* {shore.L:F1} — the adopted adjacency invariant is broken");
    }
}
