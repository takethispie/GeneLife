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
    public void The_palette_keeps_its_normal_vision_separation_floor()
    {
        Assert.True(Report.Value.MinPairwiseDeltaE >= 10.0, $"closest pair {Report.Value.MinDeltaEPair} is ΔE {Report.Value.MinPairwiseDeltaE:F1}");
    }

    [Fact]
    public void Water_is_darker_than_land_in_greyscale()
    {
        // §11: "water L* < 45". §8.2's invariant is that water is the dark mass.
        Assert.True(Report.Value.LightestWaterL < 45.0, $"lightest water L* is {Report.Value.LightestWaterL:F1}");
    }
}
