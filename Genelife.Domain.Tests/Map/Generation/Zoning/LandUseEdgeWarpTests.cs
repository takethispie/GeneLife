using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Zoning;

namespace Genelife.UnitTests.Map.Generation.Zoning;

/// <summary>
/// The tile-scale edge warp: the shipped class is the block lattice's class sampled through a
/// deterministic, seed-derived displacement. These are structural properties, not golden numbers —
/// the world is allowed to move (generator version 14 did), but it must stay a pure function of the
/// seed and it must stay contiguous enough for roads and lots.
/// </summary>
public class LandUseEdgeWarpTests
{
    private const int Extent = 768;

    private static LandUseModel Model(int seed) =>
        PassContext.ForZonedWorld(new MapOptions { Seed = seed, Width = Extent, Height = Extent }).LandUse!;

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_same_seed_warped_tile_map_is_identical_every_time()
    {
        var a = Model(20261204);
        var b = Model(20261204);

        var world = a.Siting.Terrain.Grid.World;
        for (var y = world.MinY; y <= world.MaxY; y += 7)
        for (var x = world.MinX; x <= world.MaxX; x += 7)
            Assert.Equal(a.ClassifyAt(x, y), b.ClassifyAt(x, y));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_warp_displaces_the_boundary_but_leaves_block_cores_alone()
    {
        var model = Model(20261204);
        var world = model.Siting.Terrain.Grid.World;

        // 1. A block's centre still reads as its own class: the displacement is bounded well below half a
        //    block, so the layout's fabric (the thing roads and lots resolve against) has not moved.
        for (var by = 0; by < model.BlocksY; by++)
        for (var bx = 0; bx < model.BlocksX; bx++)
        {
            var index = by * model.BlocksX + bx;
            var cx = model.BlockCentreTileX(model.BlockXOf(index));
            var cy = model.BlockCentreTileY(model.BlockYOf(index));
            if (!world.Contains(new TileCoord(cx, cy)))
                continue;

            Assert.Equal(model.ClassifyBlockAt(cx, cy), model.ClassifyAt(cx, cy));
        }

        // 2. It is not the identity either: over the whole canvas a substantial minority of tiles resolve
        //    differently, which is what a meandering edge IS.
        var moved = 0;
        var sampled = 0;
        var isolated = 0;

        for (var y = world.MinY; y <= world.MaxY; y++)
        for (var x = world.MinX; x <= world.MaxX; x++)
        {
            sampled++;
            var zone = model.ClassifyAt(x, y);
            if (zone != model.ClassifyBlockAt(x, y))
                moved++;

            // 3. Contiguity: no salt-and-pepper. A tile whose four neighbours all disagree with it would
            //    be a speck; a warped edge has none, or almost none.
            if (x > world.MinX && y > world.MinY && x < world.MaxX && y < world.MaxY
                && model.ClassifyAt(x - 1, y) != zone && model.ClassifyAt(x + 1, y) != zone
                && model.ClassifyAt(x, y - 1) != zone && model.ClassifyAt(x, y + 1) != zone)
                isolated++;
        }

        Assert.True(sampled > 0, "No window could be sampled — the extent is too small for the assertion to mean anything.");
        // The moved share is the warped boundary band (a few tiles deep on each edge), not the interior.
        Assert.InRange((double)moved / sampled, 0.005, 0.9);
        Assert.InRange((double)isolated / sampled, 0.0, 0.01);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_different_seed_warps_differently()
    {
        var a = Model(20261204);
        var b = Model(20261205);
        var world = a.Siting.Terrain.Grid.World;

        var differences = 0;
        for (var y = world.MinY; y <= world.MaxY; y += 31)
        for (var x = world.MinX; x <= world.MaxX; x += 31)
        {
            if (a.Warp.OffsetAt(x, y) != b.Warp.OffsetAt(x, y))
                differences++;
        }

        Assert.True(differences > 0, "Two seeds gave the same displacement field — the warp is not seed-derived.");
    }
}
