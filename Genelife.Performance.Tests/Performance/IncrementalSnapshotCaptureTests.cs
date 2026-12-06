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
/// Guards the SHAPE of the periodic world save: it must be captured a bounded slice per
/// tick, never in one pass under the world lock.
///
/// Before this guard the periodic save called <c>CaptureState</c> (one full-world pass
/// under the write lock) and then <c>PrepareSave</c> (a second full-world pass under the
/// read lock). Both starved the tick loop: a save stalled the in-game clock for hundreds
/// of milliseconds and the loop dropped catch-up ticks. The fix materialises a slice of
/// entities per tick, so what must never come back is a slice whose cost grows with the
/// world — that is exactly what a per-entity full-world query does.
///
/// The assertions are ratios, not absolute times, so they hold on a slow machine: a slice
/// with a fixed entity budget costs the same at 1,000 and at 4,000 genoses, and it is a
/// small fraction of one whole-world capture.
/// </summary>
[Trait("Category", "Performance")]
public class IncrementalSnapshotCaptureTests
{
    private const int SliceEntities = 80;
    private const int SmallGenoses = 1000;
    private const int LargeGenoses = 4000;

    [Fact]
    public void Capture_slices_do_not_grow_with_the_world()
    {
        // Warm up JIT and archetypes on a throwaway world.
        Measure(200);

        var small = Measure(SmallGenoses);
        var large = Measure(LargeGenoses);

        Console.WriteLine(
            $"slice budget {SliceEntities}: {SmallGenoses} genoses -> worst slice {small.WorstSliceMs:F2}ms " +
            $"({small.Slices} slices, full capture {small.FullCaptureMs:F1}ms); " +
            $"{LargeGenoses} genoses -> worst slice {large.WorstSliceMs:F2}ms " +
            $"({large.Slices} slices, full capture {large.FullCaptureMs:F1}ms)");

        Assert.True(
            large.Slices >= LargeGenoses / SliceEntities,
            $"The periodic capture made only {large.Slices} slices for {LargeGenoses} genoses at a budget of " +
            $"{SliceEntities}: it is not slicing the world.");

        Assert.True(
            large.WorstSliceMs < small.WorstSliceMs * 3 + 2,
            $"The worst slice grew from {small.WorstSliceMs:F2}ms to {large.WorstSliceMs:F2}ms when the world " +
            $"grew {LargeGenoses / (double)SmallGenoses}x. A slice must cost the same at any world size: work " +
            "that scales with the world inside a slice holds the tick's world lock for longer as the world grows.");

        Assert.True(
            large.WorstSliceMs < large.FullCaptureMs * 0.35,
            $"The worst slice took {large.WorstSliceMs:F2}ms of a {large.FullCaptureMs:F1}ms whole-world capture " +
            $"at a budget of {SliceEntities} entities. The slice is doing far more than its share of the world.");
    }

    private static (double FullCaptureMs, double WorstSliceMs, int Slices) Measure(int genoses)
    {
        var registry = new NetworkIdRegistry();
        using var engine = new SimulationEngine
        {
            // The tick's own snapshot publishing is not under test and would dominate the
            // loop that drives the slices.
            SnapshotsEnabled = false
        };
        engine.Initialize();
        try
        {
            var nextId = 1UL;
            engine.ExecuteWithWorld(world =>
            {
                var company = world.Create(new CompanyName("SliceCorp"));
                var companyId = new NetworkId(nextId++);
                world.Add(company, companyId);
                registry.AllocateWithValue(company, companyId);

                var office = world.Create(new Office("SliceOffice", company, capacity: 64));
                var officeId = new NetworkId(nextId++);
                world.Add(office, officeId);
                registry.AllocateWithValue(office, officeId);

                for (var p = 0; p < genoses / 10; p++)
                {
                    var posting = world.Create(new JobPosting(company, office, "Slice", new Money(100_00)));
                    var postingId = new NetworkId(nextId++);
                    world.Add(posting, postingId);
                    registry.AllocateWithValue(posting, postingId);

                    world.Create(new OpenPosition(posting));
                }

                for (var g = 0; g < genoses; g++)
                {
                    var genos = world.Create(
                        new GenName($"Slice_{g}"),
                        new Needs { Hunger = 70, Energy = 60, Hygiene = 50, Bladder = 40 },
                        new CurrentAction(ActionType.Idle, 0f),
                        new Alive(30));
                    var genosId = new NetworkId(nextId++);
                    world.Add(genos, genosId);
                    registry.AllocateWithValue(genos, genosId);
                }

                return true;
            });

            // Reference: one whole-world capture, the thing the periodic save must not do.
            engine.CaptureState(registry);
            var sw = Stopwatch.StartNew();
            // P2: the payload carries no entity collection, so the whole-world capture is timed and not
            // counted; that the incremental path walked every entity is proved by its own slice count below.
            engine.CaptureState(registry);
            sw.Stop();

            // The periodic path: one slice per tick, driven exactly as the loop drives it.
            engine.SnapshotSliceEntities = SliceEntities;
            var capture = engine.TryRequestWorldSave(registry);
            Assert.NotNull(capture);

            var guard = 0;
            while (!capture!.IsCompleted && guard++ < 100_000)
                engine.Tick(1f / 20f);

            Assert.True(capture.IsCompleted, "The incremental capture never completed.");
            var snapshot = capture.Result;
            Assert.NotNull(snapshot);

            return (sw.Elapsed.TotalMilliseconds, snapshot.WorstSliceMilliseconds, snapshot.Slices);
        }
        finally
        {
            engine.Shutdown();
        }
    }
}
