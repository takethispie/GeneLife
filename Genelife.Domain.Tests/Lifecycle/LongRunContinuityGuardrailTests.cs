using Genelife.Api.Services;
using Genelife.Map;
using Genelife.Messages.Events;

namespace Genelife.UnitTests.LifeStages;

/// <summary>
/// Env-gated long-run continuity harness (GDD §11.2/§11.4 — the town must
/// persist across decades). It drives the production engine for a long horizon
/// and fails if the run reaches extinction, so the silent die-off measured on
/// card t_a8ceb6ea becomes loud.
///
/// Opt-in: set <c>GENELIFE_LONG_RUN_GUARDRAIL=1</c>. Without it the test skips
/// immediately, so the default suite is not slowed; with it the run is tens of
/// seconds, cheap enough for CI on demand:
///
/// <code>
/// GENELIFE_LONG_RUN_GUARDRAIL=1 dotnet run --project Genelife.Domain.Tests/Genelife.Domain.Tests.csproj \
///   -c Release -- -class Genelife.UnitTests.LifeStages.LongRunContinuityGuardrailTests
/// </code>
///
/// Measured comparison at population 500, seed 20261129, at the product extent
/// (see the PR body):
/// <list type="bullet">
/// <item>immigration off → <b>0</b> living by year 85 (literal extinction);</item>
/// <item>pre-fix unemployment pause only (floor off) → drifts to <b>1</b>, never receives arrivals;</item>
/// <item>continuity backstop (floor 25 % of target) → holds near the floor (~125), never reaches zero.</item>
/// </list>
/// <para><b>Scenario, not fast loop</b>: it builds the product world (16,000²) and simulates 110 years on
/// it, which is not a unit test by any measure. It is opt-in on top of that
/// (<see cref="OptInVar"/>), so a default run skips it.</para>
/// </summary>
[Trait("Category", "Scenario")]
public class LongRunContinuityGuardrailTests
{
    private const int Seed = 20261129;
    private const string OptInVar = "GENELIFE_LONG_RUN_GUARDRAIL";

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Backstop_keeps_a_long_run_from_extinction()
    {
        RequireOptIn();
        var population = EnvInt("GENELIFE_GUARDRAIL_POP", 500);
        var years = EnvInt("GENELIFE_GUARDRAIL_YEARS", 110);

        var run = Run(population, years, enableImmigration: true, continuityFloorShare: 0.25m);
        var min = ExtinctionGuardrail.AssertPersists($"backstop pop={population} years={years}", run.Population);

        Assert.True(run.Arrivals > 0, "the continuity backstop must admit arrivals once below the floor");
        Console.WriteLine(
            $"[guardrail] backstop pop={population} years={years} min={min} final={run.Population[^1]} arrivals={run.Arrivals}");
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Guardrail_fails_loudly_on_a_deliberately_extincting_run()
    {
        RequireOptIn();
        var population = EnvInt("GENELIFE_GUARDRAIL_POP", 500);
        var years = EnvInt("GENELIFE_GUARDRAIL_YEARS", 110);

        // Immigration off entirely: the town is starved of the continuity path
        // the GDD names and the run decays to extinction (measured ~year 85 at
        // population 500). The guardrail must catch that, not report a pass.
        var run = Run(population, years, enableImmigration: false, continuityFloorShare: 0.25m);
        Console.WriteLine(
            $"[guardrail] extincting pop={population} years={years} min={run.Population.Min()} final={run.Population[^1]}");

        Assert.Throws<InvalidOperationException>(() =>
            ExtinctionGuardrail.AssertPersists($"extincting pop={population} years={years}", run.Population));
    }

    private static RunResult Run(int population, int years, bool enableImmigration, decimal continuityFloorShare)
    {
        using var engine = new SimulationEngine(eventConsumerProbe: new AlwaysOnProbe())
        {
            MapOptions = MapOptions.Default, // the product extent
            AllowProductExtent = true,       // ... and building it is this guardrail's point
            RandomSeed = Seed,
            SnapshotsEnabled = false         // snapshots are orthogonal to population dynamics
        };
        engine.Initialize();
        engine.GeneratePopulation(population, Seed);

        var life = engine.Economy!.Life;
        life.Immigration.Enabled = enableImmigration;
        life.Immigration.ContinuityFloor = 0;
        life.Immigration.ContinuityFloorShare = continuityFloorShare;

        var tpy = engine.Economy.Clock.TicksPerYear;
        var series = new List<int> { life.Index.TotalLiving };
        var arrivals = 0;
        var ticks = (long)years * tpy;

        for (var t = 1L; t <= ticks; t++)
        {
            engine.Tick(1f / 20f);
            while (engine.OutboundEvents.TryRead(out var e))
            {
                if (e is ImmigrantArrived)
                    arrivals++;
            }

            if (t % tpy == 0)
                series.Add(life.Index.TotalLiving);
        }

        return new RunResult(series, arrivals);
    }

    private static void RequireOptIn()
    {
        if (Environment.GetEnvironmentVariable(OptInVar) is not "1")
            Assert.Skip($"opt-in long run: set {OptInVar}=1 to run the extinction guardrail");
    }

    private static int EnvInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var value) && value > 0 ? value : fallback;

    private sealed record RunResult(IReadOnlyList<int> Population, int Arrivals);

    /// <summary>Reports presence so the engine forwards its outbound event stream.</summary>
    private sealed class AlwaysOnProbe : IEventConsumerProbe
    {
        public bool HasConsumer => true;
    }
}
