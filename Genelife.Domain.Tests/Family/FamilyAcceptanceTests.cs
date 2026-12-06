using Genelife.Api.Commands;
using Genelife.Api.Repositories;
using Genelife.Api.Services;

namespace Genelife.UnitTests.Family;

public class FamilyAcceptanceTests
{
    [Fact(Timeout = TestTimeouts.Scenario)]
    public void AdminOperationsRejectUnknownTargets()
    {
        using var engine = new SimulationEngine();
        engine.Initialize();
        engine.ExecuteWithWorld(world =>
        {
            var repository = new GenosRepository(world, engine.NetworkIds, engine.Economy);
            repository.Add("First", 30);
            repository.Add("Second", 31);
            return 0;
        });

        var cancel = engine.EnqueueAdminCommand(new CancelPregnancyCommand(
            Guid.NewGuid(), "tester", 9_999_999, "missing"));
        var trust = engine.EnqueueAdminCommand(new ReleaseTrustCommand(
            Guid.NewGuid(), "tester", 9_999_999, "missing"));
        var guardian = engine.EnqueueAdminCommand(new AssignGuardianCommand(
            Guid.NewGuid(), "tester", 9_999_999, 9_999_998, "missing"));
        engine.Tick(1f / 20f);

        foreach (var commandId in new[] { cancel, trust, guardian })
        {
            var result = engine.GetCommandResult(commandId);
            Assert.NotNull(result);
            Assert.False(result!.Accepted);
            Assert.Contains("not found", result.Error, StringComparison.OrdinalIgnoreCase);
        }
    }
}
