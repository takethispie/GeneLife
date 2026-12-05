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

    [Fact]
    [Trait("Category", "Scenario")]
    public void Every_home_is_within_the_walk_budget_of_an_office_and_a_shop()
    {
        var engine = new SimulationEngine { MapOptions = MapOptions.Default };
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

        var offenders = new List<string>();
        var worst = -1;      // -1 = no route at all (a home whose district has no office in reach)
        foreach (var home in homes)
        {
            var nearest = NearestRouted(map, home, offices);
            if (nearest < 0 || nearest > Budget)
            {
                worst = nearest < 0 ? -1 : Math.Max(worst, nearest);
                offenders.Add($"home {home.X},{home.Y} -> nearest office {(nearest < 0 ? "no route" : nearest.ToString())}");
            }
        }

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

    private static TileCoord EntryOf(World world, Entity building) =>
        world.IsAlive(building) && world.Has<Placement>(building)
            ? world.Get<Placement>(building).Entry
            : default;

    /// <summary>
    /// Routed distance to the nearest building: Manhattan first (free), then the pathfinder bounded by the
    /// budget — a route longer than the budget is not a route, which is exactly what the rule says.
    /// </summary>
    private static int NearestRouted(WorldMap map, TileCoord from, List<TileCoord> targets)
    {
        var best = -1;
        foreach (var target in targets)
        {
            var manhattan = Math.Abs(target.X - from.X) + Math.Abs(target.Y - from.Y);
            if (manhattan > Budget && (best < 0 || manhattan >= best))
                continue;
            var path = TilePathfinder.FindPath(map, from, target, Budget);
            if (path is null)
                continue;
            var length = path.Count - 1;
            if (best < 0 || length < best)
                best = length;
        }
        return best;
    }
}
