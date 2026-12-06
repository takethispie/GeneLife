using System.Data.Common;
using Genelife.Api.Persistence;

namespace Genelife.UnitTests.Services;

/// <summary>
/// The write coordinator is the fix for the Marten genos deadlock (40P01): it
/// removes the lock cycle by serialising the two concurrent document writers and
/// keeps a bounded deadlock retry as defence for a second process. These tests
/// pin the two behaviours the fix depends on.
/// </summary>
public class DocumentWriteCoordinatorTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task ExecuteAsync_NeverRunsTwoOperationsAtOnce()
    {
        var coordinator = new DocumentWriteCoordinator();
        var concurrent = 0;
        var maxObserved = 0;
        var guard = new object();

        var tasks = Enumerable.Range(0, 32).Select(_ => coordinator.ExecuteAsync(async _ =>
        {
            lock (guard)
            {
                concurrent++;
                maxObserved = Math.Max(maxObserved, concurrent);
            }

            await Task.Delay(5);

            lock (guard)
            {
                concurrent--;
            }
        }));

        await Task.WhenAll(tasks);

        Assert.Equal(1, maxObserved);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task ExecuteAsync_RetriesDeadlockUntilSuccess()
    {
        var coordinator = new DocumentWriteCoordinator();
        var attempts = 0;

        await coordinator.ExecuteAsync(_ =>
        {
            attempts++;
            if (attempts < 3)
                throw new FakeDbException("40P01");
            return Task.CompletedTask;
        });

        Assert.Equal(3, attempts);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task ExecuteAsync_RetriesSerializationFailure()
    {
        var coordinator = new DocumentWriteCoordinator();
        var attempts = 0;

        await coordinator.ExecuteAsync(_ =>
        {
            attempts++;
            if (attempts == 1)
                throw new FakeDbException("40001");
            return Task.CompletedTask;
        });

        Assert.Equal(2, attempts);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task ExecuteAsync_DoesNotRetryNonTransientFailure()
    {
        var coordinator = new DocumentWriteCoordinator();
        var attempts = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.ExecuteAsync(_ =>
        {
            attempts++;
            throw new InvalidOperationException("boom");
        }));

        Assert.Equal(1, attempts);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task ExecuteAsync_GivesUpAfterMaxAttempts()
    {
        var coordinator = new DocumentWriteCoordinator();
        var attempts = 0;

        var ex = await Assert.ThrowsAsync<FakeDbException>(() => coordinator.ExecuteAsync(_ =>
        {
            attempts++;
            throw new FakeDbException("40P01");
        }));

        Assert.Equal(5, attempts);
        Assert.Equal("40P01", ex.SqlState);
    }

    private sealed class FakeDbException(string sqlState) : DbException("transient")
    {
        public override string? SqlState => sqlState;
    }
}
