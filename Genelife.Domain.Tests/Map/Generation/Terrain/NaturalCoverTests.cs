using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Terrain;
using Genelife.Map.Generation.Zoning;

namespace Genelife.UnitTests.Map.Generation.Terrain;

/// <summary>
/// The ground cover has to vary <b>below the 64-tile chunk</b>, not only between regions
/// (card t_1b1372b8). The whole-canvas view read as four axis-aligned rectangles because the cover
/// that colours unclaimed ground was the coarse <see cref="TerrainModel.BiomeAt"/> region — and a
/// region's edge is a Whittaker band edge of pass 4's <i>linear</i> temperature ramp, so it is a
/// straight line across the map. These tests pin the two things that fixed it, so a later change
/// cannot quietly put the straight edges back:
/// <list type="bullet">
/// <item>the cover is resolved per tile (<see cref="TerrainModel.NaturalCoverAt"/>), so it differs
/// from the region map over a large share of the world;</item>
/// <item>the zoning lattice divides the chunk it is sampled in and is finer than it, so a fill can
/// change inside a chunk.</item>
/// </list>
/// </summary>
public class NaturalCoverTests
{
    private static readonly MapOptions Options = new() { Seed = 20261201, Width = 2048, Height = 2048 };

    private static readonly PassContext Context = PassContext.ForZonedWorld(Options);

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_cover_is_resolved_per_tile_not_read_off_the_region_map()
    {
        var terrain = Context.Terrain!;
        var world = terrain.Grid.World;

        var differing = 0;
        var total = 0;
        for (var y = world.MinY; y <= world.MaxY; y += 16)
        {
            for (var x = world.MinX; x <= world.MaxX; x += 16)
            {
                total++;
                if (terrain.NaturalCoverAt(x, y) != terrain.BiomeAt(x, y))
                    differing++;
            }
        }

        // The warp displaces every band edge by up to NaturalCoverWarpTiles, so the tile cover and
        // the region map disagree across a wide band along each edge — measured well over a quarter
        // of a product world. 10 % is a floor that a reverted (region-map) cover cannot reach: it
        // would score exactly 0.
        Assert.True(differing > total / 10,
            $"the per-tile cover agrees with the region map on {100.0 * (total - differing) / total:F1} % of samples — "
            + "the cover is not being resolved at the tile");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_cover_is_a_pure_function_of_the_seed_and_the_coordinate()
    {
        var again = PassContext.ForZonedWorld(Options);
        var a = Context.Terrain!;
        var b = again.Terrain!;
        var world = a.Grid.World;

        for (var y = world.MinY; y <= world.MaxY; y += 97)
        {
            for (var x = world.MinX; x <= world.MaxX; x += 97)
            {
                Assert.Equal(a.NaturalCoverAt(x, y), b.NaturalCoverAt(x, y));
                Assert.Equal(a.NaturalSubstrateAt(x, y), b.NaturalSubstrateAt(x, y));
            }
        }
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_zone_can_change_inside_a_64_tile_chunk()
    {
        // The shipped zone is quantised to the zoning lattice, so this is the measurable form of
        // "the fill changes within a 64-tile neighbourhood, not only at its boundary": if the
        // lattice were as coarse as the chunk (96 tiles, as it was), a chunk would sit inside one
        // block and every sample would be the same zone — 0 % varying.
        var landUse = Context.LandUse!;
        var world = Context.Bounds;
        int[] probes = [4, 20, 32, 44, 60];

        var chunks = 0;
        var varying = 0;
        for (var cy = world.MinY; cy + 64 <= world.MaxY; cy += 64)
        {
            for (var cx = world.MinX; cx + 64 <= world.MaxX; cx += 64)
            {
                chunks++;
                var seen = new HashSet<Zone>();
                foreach (var oy in probes)
                {
                    foreach (var ox in probes)
                        seen.Add(landUse.ClassifyAt(cx + ox, cy + oy));
                }

                if (seen.Count > 1)
                    varying++;
            }
        }

        Assert.True(varying > chunks / 10,
            $"only {100.0 * varying / chunks:F1} % of 64-tile chunks hold more than one zone — "
            + "the zoning lattice is not finer than the chunk");
    }
}
