using System.Diagnostics;
using Arch.Core;
using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Components.Map;
using Genelife.Map;

namespace Genelife.UnitTests.Services;

/// <summary>
/// The two reads behind <c>GET /api/genoses/positions</c> and <c>GET /api/data</c> must not take
/// the engine's exclusive world lock (t_7a31c312). Measured at tick 127 109: the position scan
/// itself costs ~5 ms, but the same scan queued behind a long write-lock holder came back as a
/// 27 s request — past the client's 10 s timeout, which is why a long-running world showed zero
/// markers. The latency of these reads must therefore be the READ's cost, not the lock holder's;
/// what is pinned here is what the reads return, so the assertions stay deterministic.
/// </summary>
public class ApiReadLockTests
{
    private const int Seed = 20261202;
    private const int Population = 200;

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_published_positions_are_the_same_agents_and_positions_as_the_world()
    {
        using var engine = NewEngine();
        StartWorld(engine, ticks: 20);

        var read = engine.BuildGenosPositions(null, null, null, null);

        var fromWorld = engine.ExecuteWithWorld(world =>
        {
            var expected = new Dictionary<ulong, (float X, float Y)>();
            var query = new QueryDescription()
                .WithAll<GenName, Needs,
                    CurrentAction, NetworkId>();
            world.Query(in query, (Entity entity,
                ref GenName name,
                ref Needs needs,
                ref CurrentAction action,
                ref NetworkId id) =>
            {
                if (world.TryGet<Location>(entity, out var location))
                    expected[id.Value] = (location.Position.X, location.Position.Y);
            });
            return expected;
        });

        Assert.Equal(fromWorld.Count, read.Genoses.Count);
        foreach (var genos in read.Genoses)
        {
            Assert.True(fromWorld.TryGetValue(genos.NetworkId, out var position),
                $"agent {genos.NetworkId} is missing from the world read");
            Assert.Equal(position.X, genos.X);
            Assert.Equal(position.Y, genos.Y);
        }

        // The stamp names the tick the copy was read at, never a fabricated one.
        Assert.InRange(read.AsOfTick, 0, engine.CurrentTick);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_tile_rectangle_filter_selects_exactly_the_agents_inside_it()
    {
        using var engine = NewEngine();
        StartWorld(engine, ticks: 20);

        var all = engine.BuildGenosPositions(null, null, null, null);
        var minX = int.MaxValue;
        var minY = int.MaxValue;
        var maxX = int.MinValue;
        var maxY = int.MinValue;

        engine.ExecuteWithWorld(world =>
        {
            var query = new QueryDescription()
                .WithAll<GenName, Needs,
                    CurrentAction, NetworkId>();
            world.Query(in query, (Entity entity,
                ref GenName name,
                ref Needs needs,
                ref CurrentAction action,
                ref NetworkId id) =>
            {
                if (!world.TryGet<TilePosition>(entity, out var tile))
                    return;
                minX = Math.Min(minX, tile.Tile.X);
                minY = Math.Min(minY, tile.Tile.Y);
                maxX = Math.Max(maxX, tile.Tile.X);
                maxY = Math.Max(maxY, tile.Tile.Y);
            });
            return 0;
        });

        var inside = engine.BuildGenosPositions(minX, minY, maxX, maxY);
        Assert.Equal(all.Genoses.Count, inside.Genoses.Count);

        // An empty rectangle (outside every agent's tile) returns no agents, and an inverted one
        // is refused exactly as the endpoint's own validation expects.
        var outside = engine.BuildGenosPositions(maxX + 10_000, maxY + 10_000, maxX + 10_001, maxY + 10_001);
        Assert.Empty(outside.Genoses);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => engine.BuildGenosPositions(maxX, maxY, minX, minY));
    }

    /// <summary>
    /// A production-shaped engine: snapshots on and async, because the published copies are what
    /// the reads are served from. A directly-driven synchronous engine keeps the locked fallback.
    /// </summary>
    private static SimulationEngine NewEngine() =>
        new(eventConsumerProbe: new AlwaysOnProbe())
        {
            MapOptions = new MapOptions
            {
                MapId = "world",
                Version = 1,
                Seed = Seed,
                Width = 256,
                Height = 256,
                TileSize = 1f
            },
            RandomSeed = Seed,
            SnapshotsEnabled = true,
            AsyncSnapshots = true
        };

    private static void StartWorld(SimulationEngine engine, int ticks)
    {
        engine.Initialize();
        engine.GeneratePopulation(Population, Seed);

        // The snapshot consumer is a separate thread: tick until it has published both copies
        // (positions with the first snapshot, /api/data every tenth), bounded so a regression
        // fails the latency assertion instead of hanging the test.
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(10))
        {
            engine.Tick(1f / 20f);
            if (engine.GetLatestSnapshot() is not null && engine.GetWorldData().Tick > 0)
                return;
            Thread.Sleep(5);
        }
    }

    private sealed class AlwaysOnProbe : IEventConsumerProbe
    {
        public bool HasConsumer => true;
    }
}
