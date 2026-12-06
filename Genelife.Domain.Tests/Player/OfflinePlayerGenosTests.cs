using Arch.Core;
using Genelife.Api.Repositories;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Enums;

namespace Genelife.UnitTests.Players;

/// <summary>
/// Offline-player continuity (the PO ruling): an offline player's genoses do not
/// decay at all and behave like other NPCs for everything else until the player
/// comes back online; a genos that logs off starving eats once and then freezes.
///
/// These drive the real <see cref="SimulationEngine"/> so that the derived Absent
/// marker, the system order (presence before decay) and the reconnect handover are
/// exercised together, not in isolation.
/// </summary>
public class OfflinePlayerGenosTests
{
    private const float DeltaTime = 1f / 20f;

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void FreshStart_UnconnectedPlayersGenosDoesNotDecay()
    {
        // Item 1b: a fresh engine has nobody connected, so a player-owned genos is
        // absent from the start. It must not decay even though no disconnect ever
        // happened in this process.
        using var engine = new SimulationEngine();
        engine.Initialize();
        var genosId = engine.EnsurePlayerGenos("never-logged-in");
        Assert.NotEqual(0UL, genosId);

        SetNeeds(engine, genosId, 80f, 80f, 80f, 80f);
        for (var i = 0; i < 200; i++)
            engine.Tick(DeltaTime);

        Assert.True(HasAbsent(engine, genosId));
        var needs = ReadNeeds(engine, genosId);
        Assert.Equal(80f, needs.Hunger, 3);
        Assert.Equal(80f, needs.Energy, 3);
        Assert.Equal(80f, needs.Hygiene, 3);
        Assert.Equal(80f, needs.Bladder, 3);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void LoadedPlayerGenosStartsAbsentAndDoesNotDecay()
    {
        // Item 1b, load path: after a world load nothing is connected, so the marker
        // must already be established before the first tick — otherwise a restart
        // leaves every offline player decaying and undecided.
        using var engine = new SimulationEngine();
        engine.Initialize();
        var genosId = engine.EnsurePlayerGenos("loaded-player");
        SetNeeds(engine, genosId, 80f, 80f, 80f, 80f);
        var state = engine.CaptureState(engine.NetworkIds);
        engine.Shutdown();

        using var restored = new SimulationEngine();
        restored.Restore(state, restored.NetworkIds);

        var restoredId = restored.GetPlayerGenosNetworkId("loaded-player");
        Assert.NotEqual(0UL, restoredId);
        Assert.True(HasAbsent(restored, restoredId), "a loaded player's genos must start absent");

        for (var i = 0; i < 200; i++)
            restored.Tick(DeltaTime);

        var needs = ReadNeeds(restored, restoredId);
        Assert.Equal(80f, needs.Hunger, 3);
        Assert.Equal(80f, needs.Energy, 3);
        Assert.Equal(80f, needs.Hygiene, 3);
        Assert.Equal(80f, needs.Bladder, 3);
        restored.Shutdown();
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void AbsentGenosEatsOnceThenGoesQuiet()
    {
        // Item 4: the AI acts only below CriticalThreshold, the action restores the
        // need to full, and with decay frozen there is nothing left to decide.
        using var engine = new SimulationEngine();
        engine.Initialize();
        var genosId = engine.EnsurePlayerGenos("starving-on-logout");
        SetNeeds(engine, genosId, 10f, 100f, 100f, 100f);

        for (var i = 0; i < 200; i++)
            engine.Tick(DeltaTime);

        var needs = ReadNeeds(engine, genosId);
        Assert.Equal(100f, needs.Hunger, 3);
        Assert.Equal(100f, needs.Energy, 3);
        Assert.Equal(ActionType.Idle, ReadAction(engine, genosId).Type);

        // Still quiet a long time later: no further action, no decay.
        for (var i = 0; i < 400; i++)
            engine.Tick(DeltaTime);

        Assert.Equal(100f, ReadNeeds(engine, genosId).Hunger, 3);
        Assert.Equal(ActionType.Idle, ReadAction(engine, genosId).Type);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void OnlinePlayerGenosIsNotManagedByTheAiButDoesDecay()
    {
        // Item 7's other half: an online player's genos is intent-driven. The AI must
        // not decide for it, and its needs must decay as before.
        using var engine = new SimulationEngine();
        engine.Initialize();
        var genosId = engine.EnsurePlayerGenos("present-player");
        engine.MarkPlayerConnected("present-player");
        SetNeeds(engine, genosId, 10f, 100f, 100f, 100f);

        for (var i = 0; i < 5; i++)
            engine.Tick(DeltaTime);

        Assert.False(HasAbsent(engine, genosId));
        // The AI would have started Eating (hunger 10 < threshold 50); an online
        // player's genos must be left idle for its owner instead.
        Assert.Equal(ActionType.Idle, ReadAction(engine, genosId).Type);
        // ...while decay is running again.
        Assert.True(ReadNeeds(engine, genosId).Hunger < 10f);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void ReconnectResumesDecayAndLetsTheInFlightActionComplete()
    {
        // Item 7, the high-risk one: a player reconnecting while the AI has an action
        // in flight. The action set while absent must be allowed to complete (GDD
        // 04.3) — it must NOT be re-decided or discarded — while decay resumes on the
        // needs it does not touch.
        using var engine = new SimulationEngine();
        engine.Initialize();
        var genosId = engine.EnsurePlayerGenos("reconnecting-player");
        SetNeeds(engine, genosId, 10f, 100f, 100f, 100f);

        for (var i = 0; i < 3; i++)
            engine.Tick(DeltaTime);

        var inFlight = ReadAction(engine, genosId);
        Assert.Equal(ActionType.Eating, inFlight.Type);
        Assert.True(inFlight.TimeRemaining < 5f, "the eating action should be underway");
        var bladderWhileAbsent = ReadNeeds(engine, genosId).Bladder;

        // Frozen while absent.
        for (var i = 0; i < 5; i++)
            engine.Tick(DeltaTime);
        Assert.Equal(bladderWhileAbsent, ReadNeeds(engine, genosId).Bladder, 3);

        engine.MarkPlayerConnected("reconnecting-player");
        engine.Tick(DeltaTime);

        var afterReconnect = ReadAction(engine, genosId);
        Assert.Equal(ActionType.Eating, afterReconnect.Type);
        Assert.True(
            afterReconnect.TimeRemaining < inFlight.TimeRemaining,
            "an in-flight action must be allowed to complete across the handover");
        Assert.True(
            ReadNeeds(engine, genosId).Bladder < bladderWhileAbsent,
            "decay must resume for the owner who came back online");
    }

    private static void SetNeeds(
        SimulationEngine engine,
        ulong genosNetworkId,
        float hunger,
        float energy,
        float hygiene,
        float bladder) =>
        engine.ExecuteWithWorld(world =>
        {
            world.Get<Needs>(EntityOf(engine, world, genosNetworkId)) = new Needs
            {
                Hunger = hunger,
                Energy = energy,
                Hygiene = hygiene,
                Bladder = bladder
            };
            return true;
        });

    private static Needs ReadNeeds(SimulationEngine engine, ulong genosNetworkId) =>
        engine.ExecuteWithWorld(world => world.Get<Needs>(EntityOf(engine, world, genosNetworkId)));

    private static CurrentAction ReadAction(SimulationEngine engine, ulong genosNetworkId) =>
        engine.ExecuteWithWorld(world => world.Get<CurrentAction>(EntityOf(engine, world, genosNetworkId)));

    private static bool HasAbsent(SimulationEngine engine, ulong genosNetworkId) =>
        engine.ExecuteWithWorld(world => world.Has<Absent>(EntityOf(engine, world, genosNetworkId)));

    private static Entity EntityOf(SimulationEngine engine, World world, ulong genosNetworkId)
    {
        Assert.True(engine.NetworkIds.TryGetEntity(new NetworkId(genosNetworkId), out var entity));
        Assert.True(world.IsAlive(entity));
        return entity;
    }
}
