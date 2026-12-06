using Arch.Core;
using Genelife.Api.Services;
using Genelife.Components.Employment;

namespace Genelife.UnitTests.Services;

/// <summary>
/// A down document store must not crash the host. Before the guard,
/// <c>SimulationEngine.Shutdown</c> ran the final save synchronously and
/// unguarded, so an unreachable store threw straight out of the hosted-service
/// start/stop path and crash-looped the process at startup.
/// </summary>
public class SimulationEngineShutdownTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Shutdown_swallows_a_failing_store_save()
    {
        var persistence = new ThrowingPersistence();
        var engine = new SimulationEngine(worldPersistence: persistence);

        engine.Initialize();

        // Must not throw even though the store is unreachable.
        engine.Shutdown();

        Assert.True(persistence.SaveAttempted);
    }

    private sealed class ThrowingPersistence : IWorldPersistence
    {
        public bool SaveAttempted { get; private set; }

        public IWorldSaveBatch? Build(World world, EmploymentIndex employmentIndex) => new StubBatch();

        public IWorldSaveBatchBuilder BeginBuild(World world, EmploymentIndex employmentIndex) => new StubBuilder();

        public Task SaveBatchAsync(IWorldSaveBatch batch)
        {
            SaveAttempted = true;
            throw new InvalidOperationException("store unavailable");
        }
    }

    private sealed class StubBuilder : IWorldSaveBatchBuilder
    {
        public void AddEntities(ReadOnlySpan<Entity> entities)
        {
        }

        public IWorldSaveBatch Complete() => new StubBatch();
    }

    private sealed class StubBatch : IWorldSaveBatch
    {
    }
}
