using Genelife.Api.DTOs;
using Genelife.Map;

namespace Genelife.UnitTests.Map;

/// <summary>
/// The guard in <see cref="WorldScaleGuardTests"/> is worth nothing unless it actually rejects the
/// world that caused the density cliff, so its rule is exercised here directly (the public guard
/// only scans source, and a source scan that never fires would look green forever).
///
/// The historical failure (t_25fcc9bf): a populated-world fixture created 5000 genoses in a
/// 256x256 extent and ticked it; under suite load those ticks overran the 50ms budget by
/// 12,529-28,471ms.
/// </summary>
public class WorldScaleGuardRuleTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_historical_5000_in_256x256_world_is_rejected()
    {
        var verdict = WorldScaleGuardTests.Describe(width: 256, height: 256, population: 5000);

        Assert.NotNull(verdict);
        Assert.Contains("256x256 population 5000", verdict);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_accepted_fixture_on_a_cramped_extent_is_allowed()
    {
        // The PO ruling (t_2b3900e0): keep the 256x256 geometry, drop the population well
        // below the product's. It derives from the product default (a tenth of it) rather
        // than pinning the 500 that fitted the old 5,000, so it stays below the floor
        // (LargePopulation = Default / 5) as the default moves.
        Assert.Null(WorldScaleGuardTests.Describe(
            width: 256, height: 256, population: WorldPopulation.Default / 10));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_product_world_itself_is_allowed()
    {
        Assert.Null(WorldScaleGuardTests.Describe(
            MapOptions.Default.Width,
            MapOptions.Default.Height,
            WorldPopulation.Default));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_product_population_on_a_cramped_extent_is_rejected()
    {
        // The same population the product runs, on any smaller extent, is denser than the product.
        Assert.NotNull(WorldScaleGuardTests.Describe(
            MapOptions.Default.Width / 8,
            MapOptions.Default.Height / 8,
            WorldPopulation.Default));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_over_maximum_population_is_a_rejection_test_not_a_world()
    {
        // MapCreationEndpointTests posts 9000 to prove the API rejects it; nothing is ever created.
        Assert.Null(WorldScaleGuardTests.Describe(width: 128, height: 128, population: 9000));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Small_fixtures_below_the_large_population_floor_stay_legitimate()
    {
        // Small extents with tiny populations are placement/extent fixtures — the guard does not
        // police them, and this pins that boundary so it cannot be widened quietly.
        Assert.Equal(WorldPopulation.Default / 5, WorldScaleGuardTests.LargePopulation);
        Assert.Null(WorldScaleGuardTests.Describe(width: 256, height: 256, population: WorldScaleGuardTests.LargePopulation - 1));
        Assert.NotNull(WorldScaleGuardTests.Describe(width: 256, height: 256, population: WorldScaleGuardTests.LargePopulation));
    }
}