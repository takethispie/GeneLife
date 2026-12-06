namespace Genelife.UnitTests;

/// <summary>
/// A <see cref="FactAttribute"/> for a test that builds a simulation world, carrying a hard
/// <see cref="Xunit.v3.IFactAttribute.Timeout"/> so the test fails instead of running until the host
/// dies. A test that spins or deadlocks used to run forever — there was no <c>Timeout</c> anywhere in
/// this project — which is why a full-tier run could never report a total.
///
/// <para><b>Why the timeout is per test and not global.</b> xunit.v3 4.0.3 has no assembly-level
/// timeout: <see cref="Xunit.v3.IFactAttribute.Timeout"/> (milliseconds) on the fact/theory attribute is
/// the mechanism, and <c>xunit.runner.json</c> only offers <c>longRunningTestSeconds</c>, which reports a
/// slow test but never stops it. The runner documentation also warns that timeouts are only reliable
/// with <see cref="Xunit.Sdk.ParallelAlgorithm.Conservative"/> or with parallelization off; this
/// assembly sets <see cref="Xunit.Sdk.ParallelMode.None"/> (see <c>TestAssembly.cs</c>), so the bound is
/// reliable here.</para>
///
/// <para><b>Why <see cref="FastLoopTimeoutMilliseconds"/> is 60 s.</b> The whole fast tier is 1,200-odd
/// tests over ~200 classes and the slowest world-building class costs a few seconds; a single test
/// reaching 60 s is a hang, not work, and 60 s is well under the 213-217 s that one product-extent
/// world costs — so no legitimate unit test can reach it. See the PR note for the per-class
/// measurement.</para>
/// </summary>
public class WorldFactAttribute : FactAttribute
{
    /// <summary>The bound for a fast-loop test that builds a world.</summary>
    public const int FastLoopTimeoutMilliseconds = 60_000;

    /// <summary>
    /// The bound for a <c>Scenario</c> test, which builds the product extent (16,000²): generation alone
    /// is 213-217 s of CPU, so this is a generous multiple of that, not a target.
    /// </summary>
    public const int ScenarioTimeoutMilliseconds = 900_000;

    /// <summary>
    /// The bound for a fast-loop test that is deliberately heavy but still a unit test — the one
    /// exception is <c>ChunkStoreTests.Regeneration_is_identical_over_a_thousand_chunk_order_shuffles</c>,
    /// which renders the same 256² world a thousand times on purpose. It is bounded, just not at 60 s.
    /// </summary>
    public const int HeavyTestTimeoutMilliseconds = 300_000;

    public WorldFactAttribute(int timeoutMilliseconds = FastLoopTimeoutMilliseconds) =>
        Timeout = timeoutMilliseconds;
}

/// <summary>
/// The <see cref="TheoryAttribute"/> twin of <see cref="WorldFactAttribute"/>: the rows inherit the
/// timeout from the theory attribute unless a row sets its own.
/// </summary>
public class WorldTheoryAttribute : TheoryAttribute
{
    public WorldTheoryAttribute(int timeoutMilliseconds = WorldFactAttribute.FastLoopTimeoutMilliseconds) =>
        Timeout = timeoutMilliseconds;
}

/// <summary>
/// A <c>Scenario</c> test that builds the product world. It still carries the category tag the fast loop
/// filters on, and it gets the long bound rather than the fast one.
/// </summary>
public sealed class ScenarioFactAttribute : WorldFactAttribute
{
    public ScenarioFactAttribute() : base(ScenarioTimeoutMilliseconds) { }
}

/// <summary>
/// The <see cref="TheoryAttribute"/> twin of <see cref="ScenarioFactAttribute"/>.
/// </summary>
public sealed class ScenarioTheoryAttribute : WorldTheoryAttribute
{
    public ScenarioTheoryAttribute() : base(WorldFactAttribute.ScenarioTimeoutMilliseconds) { }
}
