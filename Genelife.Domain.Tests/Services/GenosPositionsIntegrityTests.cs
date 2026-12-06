using Arch.Core;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Components.Map;
using Genelife.Enums;
using Genelife.Map;

namespace Genelife.UnitTests.Services;

/// <summary>
/// The draw-position read must never fabricate a position. A genos whose position
/// was lost (a failed placement/persistence, or a disk-exhausted write) used to be
/// served as a plausible <c>(0,0)</c> with a 200 — the agent layer then "successfully"
/// drew nothing and the failure looked like valid data (t_9ee2f1ba). These tests pin
/// the loud behaviour at the read boundary:
/// <list type="bullet">
///   <item>an agent with no <see cref="Location"/> is a fault, not a zero;</item>
///   <item>a whole-population read where every agent shares one position is refused.</item>
/// </list>
/// </summary>
public class GenosPositionsIntegrityTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_genos_without_a_location_is_refused_not_served_as_zero()
    {
        var engine = new SimulationEngine();
        engine.Initialize();

        engine.ExecuteWithWorld(world =>
        {
            // Exactly the shape the query selects (GenName, Needs, CurrentAction,
            // NetworkId) but with NO Location — the position was lost.
            world.Create(
                new GenName("Ghost"),
                new Needs(),
                new CurrentAction(ActionType.Idle, 0f),
                new NetworkId(4242));
            return 0;
        });

        var ex = Assert.Throws<InvalidOperationException>(
            () => engine.BuildGenosPositions(null, null, null, null));
        Assert.Contains("Location", ex.Message);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_whole_population_read_where_every_agent_shares_one_position_is_refused()
    {
        var engine = new SimulationEngine();
        engine.Initialize();

        engine.ExecuteWithWorld(world =>
        {
            // Every agent present and located — but all on the same spot. This is how a
            // failed placement/write presents; the read must not hand it back as valid.
            for (var i = 0; i < 5; i++)
            {
                world.Create(
                    new GenName($"Stuck {i}"),
                    new Needs(),
                    new CurrentAction(ActionType.Idle, 0f),
                    new NetworkId((ulong)(100 + i)),
                    new Location(0f, 0f));
            }
            return 0;
        });

        var ex = Assert.Throws<InvalidOperationException>(
            () => engine.BuildGenosPositions(null, null, null, null));
        Assert.Contains("degenerate", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_healthy_population_read_returns_distinct_positions()
    {
        var engine = new SimulationEngine();
        engine.Initialize();

        // The capital disc, where the client opens.
        engine.ExecuteWithWorld(world =>
        {
            for (var i = 0; i < 20; i++)
            {
                world.Create(
                    new GenName($"Citizen {i}"),
                    new Needs(),
                    new CurrentAction(ActionType.Idle, 0f),
                    new NetworkId((ulong)(1 + i)),
                    new Location(i * 3f, i * 2f));
            }
            return 0;
        });

        var batch = engine.BuildGenosPositions(null, null, null, null);

        Assert.Equal(20, batch.Genoses.Count);
        Assert.Equal(20, batch.Genoses.Select(g => (g.X, g.Y)).Distinct().Count());
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_viewport_read_may_contain_two_agents_on_one_tile()
    {
        var engine = new SimulationEngine();
        engine.Initialize();

        engine.ExecuteWithWorld(world =>
        {
            world.Create(new GenName("Twin A"), new Needs(), new CurrentAction(ActionType.Idle, 0f),
                new NetworkId(11), new Location(5f, 5f), new TilePosition(new TileCoord(5, 5)));
            world.Create(new GenName("Twin B"), new Needs(), new CurrentAction(ActionType.Idle, 0f),
                new NetworkId(12), new Location(5f, 5f), new TilePosition(new TileCoord(5, 5)));
            return 0;
        });

        // The degenerate-position guard is scoped to the whole-population read; a rect
        // that legitimately holds two agents on one tile must still answer.
        var batch = engine.BuildGenosPositions(0, 0, 9, 9);

        Assert.Equal(2, batch.Genoses.Count);
    }
}
