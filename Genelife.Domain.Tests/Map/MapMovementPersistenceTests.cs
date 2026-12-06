using Genelife.Api.Persistence;
using Genelife.Api.Repositories;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Components.Map;
using Genelife.Housing;
using Genelife.Map;

namespace Genelife.UnitTests.Map;

public class MapMovementPersistenceTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Mid_route_movement_state_round_trips()
    {
        using var engine = new SimulationEngine();
        engine.Initialize();
        var world = engine.World!;
        var genosRepo = new GenosRepository(world, engine.NetworkIds, engine.Economy, engine.MapContext);
        var id = genosRepo.Add("Mover", 30, "player-move");

        Assert.True(engine.NetworkIds.TryGetEntity(id, out var genos));
        world.Get<TilePosition>(genos) = new TilePosition(new TileCoord(2, 0));
        if (!world.Has<MovementState>(genos))
            world.Add(genos, new MovementState(4f));
        world.Get<MovementState>(genos) = new MovementState(4f)
        {
            From = new TileCoord(2, 0),
            To = new TileCoord(3, 0),
            Progress = 0.5f,
            IsMoving = true
        };
        if (!world.Has<MoveTarget>(genos))
            world.Add(genos, new MoveTarget(new TileCoord(6, 0)));

        var state = engine.CaptureState(engine.NetworkIds);
        var persisted = state.Genoses.Single(item => item.NetworkId == id.Value);
        Assert.Equal(2, persisted.TileX);
        Assert.Equal(0.5f, persisted.MoveProgress);

        using var restored = new SimulationEngine();
        restored.Restore(state, restored.NetworkIds);

        Assert.True(restored.NetworkIds.TryGetEntity(id, out var restoredGenos));
        Assert.Equal(new TileCoord(2, 0), restored.World!.Get<TilePosition>(restoredGenos).Tile);
        Assert.True(restored.World.Get<MoveTarget>(restoredGenos).HasTarget);
        Assert.Equal(new TileCoord(6, 0), restored.World.Get<MoveTarget>(restoredGenos).Tile);
        Assert.Equal(0.5f, restored.World.Get<MovementState>(restoredGenos).Progress);
    }
}
