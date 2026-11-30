using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Genelife.Api.Services;

namespace Genelife.UnitTests.Performance;

/// <summary>
/// Soak guard for the snapshot-consumer start/stop race.
///
/// The async snapshot consumer is started by the tick thread
/// (<c>SignalSnapshotConsumer</c> -&gt; <c>EnsureSnapshotConsumer</c>) and stopped by a
/// lifecycle call (<c>Initialize</c>/<c>Shutdown</c> -&gt; <c>StopSnapshotConsumer</c>),
/// which run on different threads. Before the two paths shared a gate:
/// <list type="bullet">
///   <item>a stop could observe the <see cref="Thread"/> after the field was assigned but
///     before <c>Start()</c>, and <c>Join</c> an unstarted thread —
///     <c>ThreadStateException: Thread has not been started</c>; and</item>
///   <item>the consumer lambda read the mutable <c>snapshotCancellation</c> field, so a
///     concurrent stop that nulled it threw <c>NullReferenceException</c> on the consumer
///     thread.</item>
/// </list>
/// Either failure propagated out of <c>/api/simulation/stop</c> as an HTTP 500 and failed
/// <c>EndpointParityTests.Simulation_save_and_restore_reject_invalid_state</c> — the
/// intermittent CI red this guards against.
///
/// The race window is a few hundred nanoseconds per start/stop cycle, so a fast
/// PR-gate run cannot hit it reliably: at a few thousand cycles the unguarded code still
/// passes. This soak drives tens of thousands of cycles (a live tick thread racing
/// repeated Initialize/Shutdown against one engine) to exercise both interleavings with
/// high probability; it therefore lives in the nightly performance job, not the PR gate.
/// It must stay green on correct code — a failure here is a real defect, not a flake.
/// </summary>
[Trait("Category", "Performance")]
public class SimulationEngineSnapshotRaceTests
{
    [Fact]
    public void Snapshot_consumer_start_and_stop_race_never_throws_over_a_long_soak()
    {
        var failures = new ConcurrentQueue<string>();
        var engine = new SimulationEngine { AsyncSnapshots = true };
        var stop = false;

        // The race can also throw on the consumer thread (NullReferenceException) or on a
        // lifecycle caller (ThreadStateException). A consumer-thread throw does not reach
        // the test's call stack, so observe every first-chance exception and keep the ones
        // that originate inside the engine — that is the observable the CI job failed on.
        void OnFirstChance(object? sender, FirstChanceExceptionEventArgs e)
        {
            if (e.Exception is NullReferenceException or ThreadStateException &&
                (e.Exception.StackTrace?.Contains("SimulationEngine") ?? false))
            {
                failures.Enqueue($"engine-thread:{e.Exception.GetType().Name}:{e.Exception.Message}");
            }
        }

        AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;

        var ticker = new Thread(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                try
                {
                    engine.Tick(1f / 20f);
                }
                catch (Exception ex)
                {
                    failures.Enqueue($"tick:{ex.GetType().Name}:{ex.Message}");
                }
            }
        })
        {
            IsBackground = true
        };
        ticker.Start();

        for (int i = 0; i < 20_000; i++)
        {
            try
            {
                engine.Initialize();
                engine.Shutdown();
            }
            catch (Exception ex)
            {
                failures.Enqueue($"lifecycle:{ex.GetType().Name}:{ex.Message}");
            }
        }

        Volatile.Write(ref stop, true);
        ticker.Join();
        AppDomain.CurrentDomain.FirstChanceException -= OnFirstChance;

        Assert.True(failures.IsEmpty,
            $"{failures.Count} failure(s) across 20000 start/stop cycles with a live tick thread; " +
            $"distinct: {string.Join(" | ", failures.Distinct().Take(5))}");
    }
}
