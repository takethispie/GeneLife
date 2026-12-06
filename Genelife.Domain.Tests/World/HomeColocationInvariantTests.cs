using System.Text;
using Arch.Core;
using Genelife.Api.Services;
using Genelife.Components.Company;
using Genelife.Components.Housing;
using Genelife.Components.Map;
using Genelife.Map;

namespace Genelife.UnitTests.Colocation;

/// <summary>
/// GLF-83: <b>every home is within <see cref="PlayerOnboarding.WalkBudgetTiles"/> (512) routed tiles of at
/// least one office AND at least one shop.</b>
///
/// <para>This is an <b>invariant on a generated world</b>, not a screenshot: worlds are generated, so a rule
/// that only holds for the world someone looked at is a hope. The PO's ruling keeps the extent at 16,000² and
/// forbids shrinking the map, so the answer has to be that <b>homes and workplaces share a district</b>.</para>
///
/// <para>The measurement that produced the card: nearest office to a home was <b>4,488</b> tiles and
/// <b>0 of 400</b> home→office pairs were routable, because homes and offices were drawn from the same
/// settlement seed into <i>different</i> districts.</para>
/// </summary>
public sealed class HomeColocationInvariantTests
{
    private const int Budget = 512;

    [Fact(Timeout = TestTimeouts.Scenario)]
    [Trait("Category", "Scenario")]
    public void Every_home_is_within_the_walk_budget_of_an_office_and_a_shop()
    {
        var engine = new SimulationEngine { MapOptions = MapOptions.Default, AllowProductExtent = true };
        engine.Initialize();
        engine.GeneratePopulation(2500);
        var map = engine.MapContext!.Map;

        var (homes, offices, shops) = engine.ExecuteWithWorld(world =>
        {
            var homeTiles = new List<TileCoord>();
            world.Query(in new QueryDescription().WithAll<HousingUnit>(),
                (ref HousingUnit unit) => homeTiles.Add(EntryOf(world, unit.Property)));
            homeTiles.RemoveAll(tile => tile == default);

            // Shops are offices in this world: every office is stocked by GroceryStoreService and BuyItem
            // resolves any non-closed office, so "an office" and "a shop" are the same set of buildings.
            // The rule is still asserted as one condition, and the test says why rather than pretending two.
            var officeTiles = new List<TileCoord>();
            world.Query(in new QueryDescription().WithAll<Office>(),
                (Entity entity, ref Office _) => officeTiles.Add(EntryOf(world, entity)));
            officeTiles.RemoveAll(tile => tile == default);
            return (homeTiles, officeTiles, officeTiles);
        });

        Assert.NotEmpty(offices);
        Assert.NotEmpty(homes);

        // ONE multi-source BFS from the offices outward, labelling homes as they are reached, and stopping
        // as soon as every home is labelled. A per-home search is the same answer computed the expensive way
        // (and it is what made an earlier version of this test run for tens of minutes); the invariant only
        // needs, for each home, the distance to the nearest office.
        var officeTiles = new List<(int X, int Y)>(offices.Select(tile => (tile.X, tile.Y)));
        var homeSet = new HashSet<long>(homes.Select(home => Key((home.X, home.Y))));
        var distances = new Dictionary<long, int>(homes.Count);
        var worst = -1;

        var visited = new HashSet<long>();
        var queue = new Queue<(int X, int Y, int Distance)>();
        foreach (var (x, y) in officeTiles)
        {
            visited.Add(Key((x, y)));
            queue.Enqueue((x, y, 0));
        }

        while (queue.Count > 0 && distances.Count < homeSet.Count)
        {
            var (x, y, distance) = queue.Dequeue();
            if (distance > Budget)
                continue;

            if (homeSet.Contains(Key((x, y))) && !distances.ContainsKey(Key((x, y))))
            {
                distances[Key((x, y))] = distance;
                worst = Math.Max(worst, distance);
            }

            foreach (var (dx, dy) in Neighbours)
            {
                var nx = x + dx;
                var ny = y + dy;
                var key = Key((nx, ny));
                if (!visited.Add(key))
                    continue;
                var tile = new TileCoord(nx, ny);
                if (!map.IsInBounds(tile) || !map.IsWalkable(tile))
                    continue;
                queue.Enqueue((nx, ny, distance + 1));
            }
        }

        var unlabelled = homes.Where(home => !distances.ContainsKey(Key((home.X, home.Y)))).ToList();
        var offenders = unlabelled
            .Select(home => $"home {home.X},{home.Y} -> nearest office no route within {Budget}")
            .ToList();

        File.WriteAllText("/tmp/glf83-colocation.txt", new StringBuilder()
            .AppendLine($"homes={homes.Count} offices={offices.Count} shops={shops.Count} budget={Budget}")
            .AppendLine($"homes outside the budget: {offenders.Count}")
            .AppendLine(worst < 0
                ? "worst nearest office: unroutable (no home found a route within the budget)"
                : $"worst nearest office: {worst}")
            .Append(string.Join(Environment.NewLine, offenders.Take(10)) + Environment.NewLine)
            .ToString());

        Assert.True(offenders.Count == 0,
            $"{offenders.Count} of {homes.Count} homes are outside {Budget} routed tiles of an office; " +
            $"worst = {(worst < 0 ? "unroutable" : worst.ToString())}. See /tmp/glf83-colocation.txt");
        engine.Shutdown();
    }

    private static readonly (int X, int Y)[] Neighbours = { (0, -1), (0, 1), (-1, 0), (1, 0) };

    private static long Key((int X, int Y) tile) => ((long)tile.X << 32) ^ (uint)tile.Y;

    private static TileCoord EntryOf(World world, Entity building) =>
        world.IsAlive(building) && world.Has<Placement>(building)
            ? world.Get<Placement>(building).Entry
            : default;
}
