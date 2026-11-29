namespace Genelife.UnitTests.LifeStages;

/// <summary>
/// Long-run extinction guardrail (GDD §11.2/§11.4: the town must persist across
/// decades). A run reaches extinction when the living population hits zero — the
/// engine can otherwise do so silently, with no pause, warning or failing gate.
/// This turns that into a loud failure.
/// </summary>
public static class ExtinctionGuardrail
{
    /// <summary>
    /// Throws when a sampled living-population series reaches extinction (any
    /// sample at or below <paramref name="extinctionThreshold"/>). Returns the
    /// minimum observed population so a passing run can be reported.
    /// </summary>
    public static int AssertPersists(
        string configuration,
        IReadOnlyList<int> population,
        int extinctionThreshold = 0)
    {
        if (population.Count == 0)
            throw new InvalidOperationException(
                $"Extinction guardrail: configuration '{configuration}' produced no population samples.");

        var min = int.MaxValue;
        var minSample = 0;
        for (var i = 0; i < population.Count; i++)
        {
            if (population[i] < min)
            {
                min = population[i];
                minSample = i;
            }
        }

        if (min <= extinctionThreshold)
        {
            throw new InvalidOperationException(
                $"Extinction guardrail FAILED for '{configuration}': the town reached extinction " +
                $"(population {min} at sample {minSample} of {population.Count}; threshold {extinctionThreshold}). " +
                "A long run must persist — this is a continuity regression, not a quiet decline.");
        }

        return min;
    }
}
