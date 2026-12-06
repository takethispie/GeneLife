using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Terrain;

namespace Genelife.UnitTests.Map;

/// <summary>
/// Guards the production cut-over: the generator must run the five-pass world-generation
/// pipeline, and the canvas-relative relief rule must be a no-op at the product extent.
/// </summary>
public class MapGeneratorPipelineTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Production_pipeline_is_the_five_world_generation_passes_in_order()
    {
        var pipeline = MapGenerator.CreatePipeline();

        Assert.Equal(
            new[]
            {
                PassIds.TerrainSample,
                PassIds.SettlementSiting,
                PassIds.LandUse,
                PassIds.RoadNetwork,
                PassIds.Raster
            },
            pipeline.Passes.Select(pass => pass.Id));
        Assert.Equal(LayerIds.RasterTiles, pipeline.TerminalLayer);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Canvas_relative_relief_is_a_no_op_at_the_product_extent()
    {
        var product = MapGenerator.ResolveTerrainOptions(new MapOptions
        {
            Width = MapOptions.Default.Width,
            Height = MapOptions.Default.Height
        });

        Assert.Equal(TerrainOptions.Default, product);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Canvas_relative_relief_scales_below_the_product_extent()
    {
        var small = MapGenerator.ResolveTerrainOptions(new MapOptions { Width = 512, Height = 512 });

        Assert.True(small.ReliefMinMetres < TerrainOptions.Default.ReliefMinMetres);
        Assert.True(small.ReliefMaxMetres < TerrainOptions.Default.ReliefMaxMetres);
        Assert.True(small.ReliefMinMetres >= 1);
        Assert.True(small.ReliefMaxMetres >= 2);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Below_the_product_extent_the_historical_classifier_is_the_world()
    {
        var options = new MapOptions { Width = 128, Height = 128, Seed = 12 };
        var map = new MapGenerator().Generate(options);

        // Below the product extent the pipeline cannot serve the legacy lot layer's frontage
        // contract, so the historical classifier is the world: the legacy tiered lattice is
        // present and the pipeline's road model is not (see MapGenerator.Generate).
        Assert.True(MapGenerator.UsesLotContract(options));
        Assert.Null(map.PipelineRoads);
        Assert.NotNull(map.RoadNetwork);
        Assert.Equal(128 * 128, map.Tiles.Count);
    }
}
