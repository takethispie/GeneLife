namespace Genelife.UnitTests;

/// <summary>
/// The hard per-test bounds the suite runs under. They are applied as
/// <c>[Fact(Timeout = TestTimeouts.…)]</c> / <c>[Theory(Timeout = TestTimeouts.…)]</c> on the tests
/// themselves, because that is the only hard bound xunit.v3 4.0.3 offers.
///
/// <para><b>What 4.0.3 supports, and what it does not.</b> There is no assembly-level timeout and no
/// timeout setting in the runner configuration: <see cref="Xunit.v3.IFactAttribute.Timeout"/>
/// (milliseconds, inherited by theory rows) is the mechanism, and
/// <c>Genelife.Domain.Tests.xunit.runner.json</c> only offers <c>longRunningTestSeconds</c>, which
/// <i>reports</i> a slow test but never stops it. The runner also warns that timeouts are only reliable
/// with <see cref="Xunit.Sdk.ParallelAlgorithm.Conservative"/> or with parallelization off; this assembly
/// sets <see cref="Xunit.Sdk.ParallelMode.None"/> (see <c>TestAssembly.cs</c>), so they are reliable
/// here.</para>
///
/// <para><b>Why 60 s.</b> The fast tier is ~1,250 tests over ~200 classes; the slowest world-building
/// class costs ~35 s in total and the median test is milliseconds. A single test reaching 60 s is a hang,
/// not work — and 60 s is far below the 213-217 s that one product-extent world now costs (PR #339), so
/// no legitimate unit test can reach it. Before this, nothing bounded a test: a spin ran until the host
/// died, which is why a full-tier run could never report a total.</para>
/// </summary>
public static class TestTimeouts
{
    /// <summary>The bound for a fast-loop test: 60 seconds.</summary>
    public const int FastLoop = 60_000;

    /// <summary>
    /// The bound for a <c>Scenario</c> test: a long run (years of ticks, or a generated population over
    /// many simulated days) that the fast loop excludes. 15 minutes is a generous bound, not a target.
    /// </summary>
    public const int Scenario = 900_000;

    /// <summary>
    /// The bound for a fast-loop test that is deliberately heavy but still a unit test. One exception
    /// exists — <c>ChunkStoreTests.Regeneration_is_identical_over_a_thousand_chunk_order_shuffles</c>
    /// renders the same 256² world a thousand times on purpose (~81 s measured). It is bounded, just not
    /// at 60 s.
    /// </summary>
    public const int Heavy = 300_000;
}
