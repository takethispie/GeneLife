using Genelife.Map;
using Genelife.Map.Generation.Terrain;

namespace Genelife.UnitTests.Map.Generation.Terrain;

/// <summary>
/// The coarse terrain model — world-generation passes 1–5 — is a pure, deterministic
/// function of <c>(bounds, seed, options)</c>. These tests pin that purity and the
/// structural invariants the study asserts at generation time
/// (<c>01-terrain-and-climate/README.md</c> §5.3, §11).
/// </summary>
public class TerrainModelTests
{
    private const int Extent = 8000; // 500x500 coarse cells — fast, still a real build

    private static TerrainModel Build(int seed = 20261130, int extent = Extent) =>
        TerrainModelBuilder.Build(new MapOptions { Seed = seed, Width = extent, Height = extent });

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_model_is_byte_identical_across_runs()
    {
        var a = Build();
        var b = Build();

        Assert.Equal(a.Grid.CellCount, b.Grid.CellCount);
        Assert.Equal(a.Anchors, b.Anchors);
        Assert.Equal(a.ReliefMetres, b.ReliefMetres);
        Assert.Equal(a.EdgeDistanceTiles, b.EdgeDistanceTiles);
        Assert.Equal(a.ElevationDm, b.ElevationDm);
        Assert.Equal(a.SlopePercent, b.SlopePercent);
        Assert.Equal(a.FilledDm, b.FilledDm);
        Assert.Equal(a.FlowAccumulation, b.FlowAccumulation);
        Assert.Equal(a.Downstream, b.Downstream);
        Assert.Equal(a.PopOrder, b.PopOrder);
        Assert.Equal(a.Water, b.Water);
        Assert.Equal(a.LakeId, b.LakeId);
        Assert.Equal(a.RiverWidthTiles, b.RiverWidthTiles);
        Assert.Equal(a.TemperatureDeciC, b.TemperatureDeciC);
        Assert.Equal(a.PrecipitationMm, b.PrecipitationMm);
        Assert.Equal(a.Biome, b.Biome);
        Assert.Equal(a.Material, b.Material);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_different_seed_makes_a_different_world()
    {
        var a = Build(1);
        var b = Build(2);

        Assert.NotEqual(a.ElevationDm, b.ElevationDm);
        Assert.NotEqual(a.Biome, b.Biome);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Elevation_never_dips_below_the_floor_and_stays_inside_the_relief_budget()
    {
        var options = TerrainOptions.Default;
        var model = Build();

        foreach (var value in model.ElevationDm)
        {
            Assert.True(value >= options.FloorMetres * 10, $"elevation {value} dm is below the floor");
            Assert.True(value <= (options.FloorMetres + options.ReliefMaxMetres) * 10, $"elevation {value} dm exceeds the relief ceiling");
        }
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Every_cell_has_exactly_one_downstream_and_the_flow_graph_is_a_forest()
    {
        var model = Build();

        // Out-degree is one by construction; the load-bearing property is that there is no cycle.
        // The graph is walked rather than compared against the priority-flood pop order, because
        // the single-outlet re-route legitimately re-points cells inside a flat basin.
        Assert.True(TerrainValidation.FlowGraphIsForest(model), "the flow graph contains a cycle");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void River_widths_stay_inside_the_hard_bounds()
    {
        var model = Build();
        var rivers = 0;

        for (var c = 0; c < model.Grid.CellCount; c++)
        {
            if (model.Water[c] != WaterClass.River)
                continue;
            rivers++;
            Assert.InRange(model.RiverWidthTiles[c], 3, 200);
        }

        Assert.True(rivers > 0, "the 2048 world produced no rivers at all");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Filled_elevation_never_falls_below_the_terrain()
    {
        var model = Build();

        for (var c = 0; c < model.Grid.CellCount; c++)
            Assert.True(model.FilledDm[c] >= model.ElevationDm[c], $"cell {c} was filled below its own elevation");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_biome_layer_only_contains_declared_ids()
    {
        var model = Build();
        var declared = new HashSet<byte>(BiomeIds.All.Select(b => (byte)b));

        foreach (var value in model.Biome)
            Assert.Contains(value, declared);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Precipitation_is_a_physical_annual_total()
    {
        var options = TerrainOptions.Default;
        var model = Build();

        foreach (var value in model.PrecipitationMm)
            Assert.InRange(value, options.PrecipitationMinMm, options.PrecipitationMaxMm);
    }
}
