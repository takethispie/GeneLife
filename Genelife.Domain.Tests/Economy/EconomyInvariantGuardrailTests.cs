using Arch.Core;
using Genelife.Api.Services;
using Genelife.Application.Systems;
using Genelife.Components.Gen;
using Genelife.Enums;
using Genelife.Values;

namespace Genelife.UnitTests.Economy;

/// <summary>
/// PR-time guardrails for the economy invariants that were previously only
/// <em>reported</em> (nightly performance job) or spot-checked. These run in the
/// fast tier on every push and cost no wall-clock, so a regression fails loudly
/// at PR time instead of surfacing days later.
///
/// 1. <b>Money conservation</b> — the total money supply must move by exactly the
///    ledger's own net (sources − sinks). Any leak (a transfer that debits
///    without crediting, or a mint without a ledger entry) shows up as a non-zero
///    gap here.
/// 2. <b>Need restoration</b> — a need is brought to exactly 100 by the
///    action-completion branch. The in-flight trickle alone leaves it short for a
///    normal-length action (Eating from 5 gains only ~40 over its 5 s), so a
///    second writer that clobbers the action before it completes is what silently
///    starves a genos. Both directions are asserted, plus an end-to-end check that
///    restoration actually happens at scale.
/// </summary>
public class EconomyInvariantGuardrailTests
{
    private const float DeltaTime = 1f / 20f;

    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(60, 21)]
    [InlineData(60, 99)]
    [InlineData(120, 7)]
    public void MoneySupply_MovesExactlyByTheLedgerNet(int genoses, int seed)
    {
        using var engine = Seeded(genoses, seed);

        var before = engine.Economy!.TotalMoneySupply();
        var sourceBefore = engine.Economy.Ledger.SourceTotal;
        var sinkBefore = engine.Economy.Ledger.SinkTotal;

        var ticks = engine.Economy.Clock.TicksPerYear;
        for (var i = 0; i < ticks; i++)
            engine.Tick(DeltaTime);

        var after = engine.Economy.TotalMoneySupply();
        var conservationGap = (after - before) -
                              ((engine.Economy.Ledger.SourceTotal - sourceBefore) -
                               (engine.Economy.Ledger.SinkTotal - sinkBefore));

        Assert.Equal(Money.Zero, conservationGap);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void NeedReachesFull_OnlyWhenTheActionCompletes()
    {
        var world = World.Create();
        var genos = world.Create(
            new Needs { Hunger = 5f, Energy = 100f, Hygiene = 100f, Bladder = 100f },
            new CurrentAction(ActionType.Eating, 5f));
        var action = new ActionSystem(world);

        // In-flight: the trickle (8/s) must not be able to top hunger up to 100.
        ((ISimulationSystem)action).Update(new SimulationContext(1, DeltaTime));
        Assert.True(world.Get<Needs>(genos).Hunger < 100f,
            "the in-flight trickle restored hunger to full - a need must only reach 100 on completion");

        // Run to completion, then assert the full restore happened.
        for (var t = 0; t < 1_000 && world.Get<CurrentAction>(genos).Type != ActionType.Idle; t++)
            ((ISimulationSystem)action).Update(new SimulationContext(t + 2, DeltaTime));

        Assert.Equal(ActionType.Idle, world.Get<CurrentAction>(genos).Type);
        Assert.Equal(100f, world.Get<Needs>(genos).Hunger);
    }

    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(ActionType.Eating, 5f)]
    [InlineData(ActionType.Sleeping, 8f)]
    [InlineData(ActionType.Showering, 3f)]
    [InlineData(ActionType.UsingToilet, 2f)]
    public void CompletedAction_RestoresItsNeedToExactlyFull(ActionType action, float duration)
    {
        var world = World.Create();
        var genos = world.Create(
            new Needs { Hunger = 5f, Energy = 5f, Hygiene = 5f, Bladder = 5f },
            new CurrentAction(action, duration));
        var system = new ActionSystem(world);

        for (var t = 0; t < 2_000 && world.Get<CurrentAction>(genos).Type != ActionType.Idle; t++)
            ((ISimulationSystem)system).Update(new SimulationContext(t + 1, DeltaTime));

        Assert.Equal(ActionType.Idle, world.Get<CurrentAction>(genos).Type);
        var needs = world.Get<Needs>(genos);
        var restored = action switch
        {
            ActionType.Eating => needs.Hunger,
            ActionType.Sleeping => needs.Energy,
            ActionType.Showering => needs.Hygiene,
            ActionType.UsingToilet => needs.Bladder,
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };
        Assert.Equal(100f, restored);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void RealRun_RestoresNeedsToFull()
    {
        using var engine = Seeded(120, seed: 21);

        // Five years, sampled every 10 ticks. Hunger decays 0.5/s (2.5 per sim-month)
        // from the generator's ~100 and the decision threshold is 50, so a one-year run
        // only samples the pre-restoration decay; and `full` at ONE tick is an instant —
        // a population mid-cycle can legitimately show none — so the guard tracks the
        // best sample over the run rather than a single end-of-year count.
        var clock = engine.Economy!.Clock;
        var ticks = 5 * clock.TicksPerYear;
        var full = 0;

        for (var i = 0; i < ticks; i++)
        {
            engine.Tick(DeltaTime);
            if (engine.CurrentTick % 10 != 0)
                continue;

            engine.ExecuteWithWorld(world =>
            {
                var query = new QueryDescription().WithAll<Needs>().WithNone<Dead>();
                var atFull = 0;
                world.Query(in query, (ref Needs needs) =>
                {
                    if (needs.Hunger >= 99f)
                        atFull++;
                });
                full = Math.Max(full, atFull);
                return 0;
            });
        }

        Assert.True(full > 0,
            "no genos reached full hunger in five years of simulation - need restoration is disabled");
    }

    /// <summary>
    /// V5 balance bands, asserted in the PR tier now that pedro's rebalance has
    /// landed (master <c>ede655b</c>). Runs the reference case (200 genoses, seed 21)
    /// over the decade horizon the bands are defined at, and asserts the final year.
    /// Measured 2026-11-27: rent burden 0.2917, Gini 0.5503 — inside 0.40 / 0.70.
    /// This is the per-push guard; the nightly perf tier asserts the same bands
    /// across 60/200/1k/2k.
    ///
    /// <para><b>What Gini means here (GLF-67): measured as the Gini of each life's MEAN (wallet + savings)
    /// sampled across the snapshot window</b> — one sample per in-game day, up to
    /// <c>DaysPerMonth × 12</c> points per living life (<c>WealthWindowSystem</c>) — <b>because rent and wages
    /// post on different periods.</b> An end-of-year instant lands in the rent-day trough: rent has been
    /// taken and the day's wages have not arrived, so the instant measures the payment calendar, not the
    /// distribution. Read as an instant, the same world reported <b>0.9727</b> at the year-end tick while
    /// 2,160 within-year samples ranged <b>0.0622–0.3602</b> (mean 0.1572), <b>0/2160</b> above this ceiling.</para>
    ///
    /// <para><b>If a future reader wants to assert the trough itself, that is a different metric and it needs
    /// its own name</b> — the trough is real and it is designed (daily rent drains wallets between wage
    /// postings); it is simply not the distribution this band is about.</para>
    /// </summary>
    /// <summary>
    /// <b>Scenario, not fast loop — and not a unit test at all.</b> The owner's ruling (2026-12-06):
    /// "a test is invariant, a unit test shouldn't check for good balancing". This one asserts a V5
    /// <i>balance target</i> (a rent-burden band and a Gini band) on the product world; a target is a
    /// design decision that moves with tuning, not an invariant that must never be violated. It is
    /// tagged rather than deleted or re-pinned: the number is a real measurement, it just is not a gate.
    /// </summary>
    [Fact(Timeout = TestTimeouts.Scenario)]
    [Trait("Category", "Scenario")]
    public void RentBurden_And_Gini_MeetV5Targets()
    {
        using var engine = Seeded(200, seed: 21);

        var ticks = 10 * engine.Economy!.Clock.TicksPerYear;
        for (var i = 0; i < ticks; i++)
            engine.Tick(DeltaTime);

        var rentBurden = engine.Economy.Housing.MetricHistory[^1].MedianRentBurden;
        var gini = engine.Economy.MetricHistory[^1].Gini;

        Assert.True(rentBurden <= 0.40m,
            $"median rent burden {rentBurden:F4} exceeds the V5 ceiling 0.40 (200 / seed 21)");
        // GLF-96: a band with one limit is a promise; a band with two limits is a TEST. Observed
        // 0.5626 in isolated runs on the 100-tick fast clock once the housing allocator had a total
        // ordering (before that, an unordered set decided who got which home and the same seed produced
        // different economies depending on how much work the process had done first — 0.9072 isolated vs
        // 0.9727 in-suite on one head). The 0.70 ceiling stays as the V5 promise; this narrow window makes
        // any ordering wobble a build failure instead of drift inside a tolerance nobody is watching.
        Assert.InRange(gini, 0.55m, 0.58m);

        Assert.True(gini <= 0.70m,
            $"Gini {gini:F4} exceeds the V5 ceiling 0.70 (200 / seed 21)");
    }

    private static SimulationEngine Seeded(int genoses, int seed)
    {
        var engine = new SimulationEngine();
        engine.ClockOptions = TestClock.Fast();
        engine.Initialize();
        engine.ExecuteWithWorld(world =>
        {
            var generator = new PopulationGenerator(
                world,
                engine.NetworkIds,
                engine.Economy!,
                engine.EmploymentIndex!,
                relationshipIndex: engine.Relationships,
                relationshipService: engine.RelationshipService!,
                relationshipOptions: engine.RelationshipOptions);
            generator.Generate(genoses, seed: seed);
            return 0;
        });
        return engine;
    }
}
