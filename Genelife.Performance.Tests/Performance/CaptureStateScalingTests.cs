using System.Diagnostics;
using Arch.Core;
using Genelife.Api.Services;
using Genelife.Components.Company;
using Genelife.Components.Employment;
using Genelife.Components.Gen;
using Genelife.Enums;
using Genelife.Values;

namespace Genelife.UnitTests.Performance;

/// <summary>
/// Guards the SHAPE of <see cref="SimulationEngine.CaptureState"/>'s cost.
///
/// The periodic world save captures the whole world while holding the engine's
/// exclusive world lock, and the tick needs that same lock: every millisecond the
/// capture holds it is a millisecond the in-game clock stands still. So the capture
/// must stay LINEAR in entity count. It was not: the posting section asked
/// <c>OfficeSeatAccounting.OpenSeatsForPosting</c> per posting, and that helper runs a
/// full <c>World.Query&lt;OpenPosition&gt;</c> — O(postings x open seats), which is how an
/// 11.6k-entity world came to take seconds.
///
/// A ratio assertion is used rather than an absolute budget: absolute times move with the
/// machine, the ratio does not. Quadrupling the posting/seat count quadruples a linear
/// capture and multiplies a quadratic one by sixteen.
/// </summary>
[Trait("Category", "Performance")]
public class CaptureStateScalingTests
{
    private const int BaseCount = 500;
    private const int LargeCount = 2000;
    // Per-entity cost: a linear capture holds it flat, a quadratic one grows it with the
    // posting count (4x here). The gate sits between them.
    private const double MaxPerEntityFactor = 2.5;

    [Fact]
    public void Capture_stays_linear_in_postings_and_open_seats()
    {
        // Warm up JIT + archetypes so the first measurement is not the slow one.
        Measure(50, 50);

        var baseline = Measure(BaseCount, BaseCount);
        var large = Measure(LargeCount, LargeCount);
        // Seats are postings x seats-per-posting, so the large world holds 16x the entities
        // of the base one. Total time therefore is NOT expected to stay flat — a linear
        // capture is 16x slower. What must stay flat is the cost PER ENTITY: a capture that
        // re-scans the world per posting (the #303 bug) grows it with the posting count.
        var basePerEntity = baseline.Milliseconds / Math.Max(baseline.Entities, 1);
        var largePerEntity = large.Milliseconds / Math.Max(large.Entities, 1);
        var factor = largePerEntity / Math.Max(basePerEntity, 1e-9);

        Console.WriteLine(
            $"CaptureState scaling: {BaseCount} postings/seats = {baseline.Milliseconds:F1}ms over {baseline.Entities} entities " +
            $"({basePerEntity * 1000:F2}us/entity), {LargeCount} postings/seats = {large.Milliseconds:F1}ms over " +
            $"{large.Entities} entities ({largePerEntity * 1000:F2}us/entity), per-entity factor={factor:F2}x");

        Assert.True(
            factor < MaxPerEntityFactor,
            $"CaptureState's cost per entity grew {factor:F2}x when the posting count grew " +
            $"{LargeCount / (double)BaseCount}x ({basePerEntity * 1000:F2}us -> {largePerEntity * 1000:F2}us per entity). " +
            "A superlinear capture holds the tick's world lock for longer as the world grows, which is what freezes " +
            "the in-game clock during a save.");
    }

    private static (double Milliseconds, int Entities) Measure(int postings, int openSeatsPerPosting)
    {
        var registry = new NetworkIdRegistry();
        using var engine = new SimulationEngine();
        engine.Initialize();
        try
        {
            var nextId = 1UL;
            engine.ExecuteWithWorld(world =>
            {
                var company = world.Create(new CompanyName("ScalingCorp"));
                var companyId = new NetworkId(nextId++);
                world.Add(company, companyId);
                registry.AllocateWithValue(company, companyId);

                var office = world.Create(new Office("ScalingOffice", company, capacity: postings * openSeatsPerPosting + 1));
                var officeId = new NetworkId(nextId++);
                world.Add(office, officeId);
                registry.AllocateWithValue(office, officeId);

                for (var p = 0; p < postings; p++)
                {
                    var posting = world.Create(new JobPosting(company, office, "Scaling", new Money(100_00)));
                    var postingId = new NetworkId(nextId++);
                    world.Add(posting, postingId);
                    registry.AllocateWithValue(posting, postingId);

                    for (var seat = 0; seat < openSeatsPerPosting; seat++)
                    {
                        var open = world.Create(new OpenPosition(posting));
                        var openId = new NetworkId(nextId++);
                        world.Add(open, openId);
                        registry.AllocateWithValue(open, openId);
                    }
                }

                // Genoses: the bulk of a real world, and the baseline the capture walks anyway.
                for (var g = 0; g < 2000; g++)
                {
                    var genos = world.Create(
                        new GenName($"Scaling_{g}"),
                        new Needs { Hunger = 70, Energy = 60, Hygiene = 50, Bladder = 40 },
                        new CurrentAction(ActionType.Idle, 0f),
                        new Alive(30));
                    var genosId = new NetworkId(nextId++);
                    world.Add(genos, genosId);
                    registry.AllocateWithValue(genos, genosId);
                }

                return true;
            });

            // One discard run, then the measured run.
            engine.CaptureState(registry);
            var entities = engine.World!.Size;
            var sw = Stopwatch.StartNew();
            var state = engine.CaptureState(registry);
            sw.Stop();
            Assert.Equal(postings, state.Postings.Count);
            return (sw.Elapsed.TotalMilliseconds, entities);
        }
        finally
        {
            engine.Shutdown();
        }
    }
}
