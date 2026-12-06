using Genelife.Api.Repositories;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Family;

namespace Genelife.UnitTests.Family;

public class TraitAcceptanceTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void PlayerAndAdminCreationPathsAddTraits()
    {
        using var engine = new SimulationEngine();
        engine.Initialize();

        var playerId = engine.EnsurePlayerGenos("alice");
        Assert.NotEqual(0UL, playerId);

        var adminId = engine.ExecuteWithWorld(world =>
        {
            var repository = new GenosRepository(world, engine.NetworkIds, engine.Economy, engine.MapContext);
            return repository.Add("Admin Genos", 30).Value;
        });

        foreach (var id in new[] { playerId, adminId })
        {
            Assert.True(engine.NetworkIds.TryGetEntity(new NetworkId(id), out var entity));
            Assert.True(engine.World!.Has<Traits>(entity));
            Assert.True(TraitValidation.IsValid(engine.World.Get<Traits>(entity)));
        }
    }
}
