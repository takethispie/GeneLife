using Arch.Core;
using Genelife.Map;

namespace Genelife.UnitTests.Map;

/// <summary>
/// The world-generation rule for where a new genos is placed — the population
/// distribution.
///
/// <para>
/// The rule is a <b>settlement model</b> (<see cref="MapSpawner.FindSettlementTile"/>):
/// agents cluster into compact towns, the largest of which (the capital) is centred
/// on the world origin, the client's default view.
/// </para>
/// </summary>
public class InitialPopulationSpreadTests
{
    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Settlement_placement_is_a_pure_function_that_stays_in_a_settlement()
    {
        using var world = World.Create();
        var map = MapContext.Generate(
            world,
            new MapOptions { Seed = 4, Width = 4096, Height = 4096 },
            new MapGenerationOptions { RoadSpacing = 10, WaterFraction = 0.02f });
        var bounds = map.Options.Bounds;

        var tiles = new HashSet<TileCoord>();
        var capital = 0;
        for (ulong sequence = 1; sequence <= 1000; sequence++)
        {
            var first = MapSpawner.FindSettlementTile(map, sequence);
            Assert.Equal(first, MapSpawner.FindSettlementTile(map, sequence)); // pure
            Assert.True(map.Map.IsWalkable(first));                          // walkable
            Assert.True(bounds.Contains(first));                             // in bounds
            tiles.Add(first);

            if (InDisc((first.X, first.Y), 0, 0, MapSpawner.CapitalRadius))
                capital++;
        }

        // Distinct sequences land on distinct tiles (collisions are rare by design).
        Assert.True(tiles.Count > 985, $"only {tiles.Count} distinct tiles for 1000 sequences");

        // ~60% of the draw is in the capital; the rest is in the satellites — never a
        // uniform smear and never a single point.
        Assert.True(capital > 400 && capital < 800, $"capital held {capital}/1000 (expected ~600)");
    }

    // ── helpers ────────────────────────────────────────────────────────────────

    private static bool InDisc((int X, int Y) tile, int cx, int cy, int radius)
    {
        var dx = tile.X - cx;
        var dy = tile.Y - cy;
        return dx * dx + dy * dy <= radius * radius;
    }
}
