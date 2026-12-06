using Genelife.Api.DTOs;

namespace Genelife.UnitTests.Services;

/// <summary>
/// The population a creation path resolves to, as one rule (PO ruling, t_2f5f2dff):
/// starting a world builds the map AND the population on it.
///
/// <para>The start paths themselves — that a start creates the map and the population, that a
/// rebuild does not inherit the replaced world's clock, and that boot serves a saved empty world
/// loudly — can only be exercised by standing up a world or creating a map, which is not a unit
/// test and is not asserted in this project.</para>
/// </summary>
public class SimulationStartTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Resolve_is_one_rule_for_every_creation_path()
    {
        // Absent count (POST /api/simulation/start has no body): the world's default.
        Assert.Equal(WorldPopulation.Default, WorldPopulation.Resolve(null));

        // An explicit count is honoured as given — including an explicit zero, which is
        // an admin asking for an empty world (POST /api/map/create).
        Assert.Equal(64, WorldPopulation.Resolve(64));
        Assert.Equal(0, WorldPopulation.Resolve(0));

        // Above the ceiling the map-create endpoint rejects the request; the resolution
        // itself never hands the generator more than the world allows.
        Assert.Equal(WorldPopulation.Maximum, WorldPopulation.Resolve(WorldPopulation.Maximum + 1));
    }
}
