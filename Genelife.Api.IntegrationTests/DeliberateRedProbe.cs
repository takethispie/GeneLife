// TEMPORARY — deliberate-red probe for kanban card t_92d3419c.
// Proves the `integration` CI job actually fails on a red test (i.e. the job can
// go red, so a green run is meaningful). This branch/PR is closed without merging.
using Xunit;

namespace Genelife.UnitTests;

[Trait("Category", "Integration")]
public sealed class DeliberateRedProbe
{
    [Fact]
    public void Deliberate_failure_for_the_ci_red_proof() =>
        Assert.True(false, "deliberate red: t_92d3419c CI red-proof — the integration job must fail here");
}
