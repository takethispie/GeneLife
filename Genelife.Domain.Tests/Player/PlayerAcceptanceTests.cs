using System.Text.Json;
using Arch.Core;
using Genelife.Api.Commands;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Enums;
using Genelife.Player;

namespace Genelife.UnitTests.Players;

public class PlayerAcceptanceTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void ThirtyTwoPlayersSubmitCommandsInOneTickWithoutLoss()
    {
        var queue = new CommandQueue();
        using var engine = new SimulationEngine(commandQueue: queue);
        engine.Initialize();

        var players = new List<(string PlayerId, ulong GenosId, Guid CommandId)>();
        for (var i = 0; i < 32; i++)
        {
            var playerId = $"soak-{i:00}";
            var genosId = engine.EnsurePlayerGenos(playerId);
            Assert.NotEqual(0UL, genosId);
            var commandId = Guid.NewGuid();
            players.Add((playerId, genosId, commandId));
            Assert.True(queue.TryEnqueue(ChooseContinuation(commandId, playerId, genosId, "Heir", 1), out _));
        }

        engine.Tick(1f / 20f);
        for (var tick = 0; tick < 100; tick++)
            engine.Tick(1f / 20f);

        foreach (var (playerId, _, commandId) in players)
        {
            var result = engine.GetPlayerCommandResult(commandId);
            Assert.NotNull(result);
            Assert.Equal(PlayerCommandStatus.Applied, result!.Status);
            Assert.True(engine.Players.TryGet(playerId, out var profile));
            Assert.Equal(PlayerContinuationPolicy.Heir, profile.ContinuationPolicy);
        }

        Assert.Equal(32, engine.Players.Players.Count);
        Assert.Equal(32, engine.BuildPlayerOverview().Active);
        Assert.Equal(32, engine.BuildPlayerLives(100, 0, null, "active").Total);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void RespawnPlayerAsChild_CreatesAControlledChildOfTheDeadGenos()
    {
        using var engine = new SimulationEngine();
        engine.Initialize();
        var oldGenosId = engine.EnsurePlayerGenos("respawn-player");
        Assert.NotEqual(0UL, oldGenosId);

        var world = engine.World!;
        Assert.True(engine.NetworkIds.TryGetEntity(new NetworkId(oldGenosId), out var oldGenos));
        world.Add(oldGenos, new Dead(engine.CurrentTick, DeathCause.Age));
        engine.Economy!.Life.DeathQueue.Add(oldGenos);

        for (var i = 0; i < 100; i++)
            engine.Tick(1f / 20f);

        Assert.True(engine.Players.TryGet("respawn-player", out var profile));
        Assert.True(profile.AwaitingContinuation);
        Assert.Equal(oldGenosId, profile.LastGenosNetworkId);
        Assert.NotNull(profile.LastGenosName);
        Assert.True(engine.TryDequeuePlayerLifecycleNotice(out var died));
        Assert.Equal("died", died.Kind);
        Assert.NotEqual(0UL, profile.PendingRespawnGenosNetworkId);

        var result = engine.RespawnPlayerAsChild("respawn-player");

        Assert.True(result.Success);
        Assert.NotEqual(0UL, result.GenosNetworkId);
        Assert.NotEqual(oldGenosId, result.GenosNetworkId);
        Assert.Equal(result.GenosNetworkId, engine.GetPlayerGenosNetworkId("respawn-player"));
        Assert.False(profile.AwaitingContinuation);
        Assert.NotEqual(Entity.Null, profile.ControlledGenos);
        Assert.True(world.Has<PlayerControlled>(profile.ControlledGenos));
        Assert.Equal(result.GenosNetworkId, world.Get<NetworkId>(profile.ControlledGenos).Value);

        Assert.True(engine.NetworkIds.TryGetEntity(new NetworkId(result.GenosNetworkId), out var child));
        Assert.Equal(engine.Economy.Life.Policy.WorkStartAge, world.Get<Alive>(child).Age);
        Assert.True(engine.NetworkIds.TryGetEntity(new NetworkId(oldGenosId), out var parent));
        Assert.Contains(child, engine.Relationships.ChildrenOf(parent));
    }

    private static PlayerActionIntent ChooseContinuation(
        Guid commandId,
        string playerId,
        ulong genosId,
        string policy,
        long sequence) =>
        new()
        {
            PlayerId = playerId,
            Sequence = sequence,
            GenosNetworkId = genosId,
            Kind = PlayerActionKind.ChooseContinuation,
            Payload = JsonSerializer.SerializeToElement(new { policy }),
            CommandId = commandId
        };
}
