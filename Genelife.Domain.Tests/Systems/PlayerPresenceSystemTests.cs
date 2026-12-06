using System.Collections.Concurrent;
using Arch.Core;
using Genelife.Components.Gen;
using Genelife.Application.Systems;

namespace Genelife.UnitTests.Systems;

/// <summary>
/// The Absent marker is DERIVED from the engine's connected-player registry, so a
/// player-owned genos is absent by default and becomes online only when its owner
/// connects. This is what makes a world load, a never-connected player and an heir
/// attached to an away player all behave as offline without a disconnect event.
/// </summary>
public class PlayerPresenceSystemTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_MarksOwnedGenosesAbsentUntilTheirOwnerConnects()
    {
        var world = World.Create();
        var connected = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var owned = world.Create(new PlayerControlled("alice"));
        var npc = world.Create();
        var system = new PlayerPresenceSystem(world, connected);

        system.Update(5);
        Assert.True(world.Has<Absent>(owned));
        Assert.Equal(5, world.Get<Absent>(owned).SinceTick);
        Assert.False(world.Has<Absent>(npc));

        connected["alice"] = 0;
        system.Update(9);
        Assert.False(world.Has<Absent>(owned));

        connected.TryRemove("alice", out _);
        system.Update(11);
        Assert.True(world.Has<Absent>(owned));
        Assert.Equal(11, world.Get<Absent>(owned).SinceTick);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_DerivesAbsenceForAGenosCreatedWhileItsOwnerIsAway()
    {
        // The offline-heir case: the player-owned entity appears AFTER the owner went
        // away, with no connect/disconnect event of its own, and is still absent.
        var world = World.Create();
        var connected = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var system = new PlayerPresenceSystem(world, connected);
        connected["alice"] = 0;
        system.Update(1);
        connected.TryRemove("alice", out _);

        var heir = world.Create(new PlayerControlled("alice"));
        system.Update(2);

        Assert.True(world.Has<Absent>(heir));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_LeavesOwnerlessGenosPresent()
    {
        // A player-controlled genos with no owner id keeps its old behaviour: needs
        // decay and the AI leaves it alone, rather than being frozen forever.
        var world = World.Create();
        var connected = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var orphan = world.Create(new PlayerControlled(string.Empty));
        var system = new PlayerPresenceSystem(world, connected);

        system.Update(1);

        Assert.False(world.Has<Absent>(orphan));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_AllocatesZeroBytesPerTick()
    {
        var world = World.Create();
        var connected = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        for (var i = 0; i < 100; i++)
            world.Create(new PlayerControlled($"player-{i}"));
        var system = new PlayerPresenceSystem(world, connected);

        // Warm up: the first pass pays Arch's query-cache build and the marker add.
        system.Update(1);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var before = GC.GetAllocatedBytesForCurrentThread();
        system.Update(2);
        var after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, after - before);
    }
}
