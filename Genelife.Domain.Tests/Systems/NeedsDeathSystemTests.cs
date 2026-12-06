using Arch.Core;
using Genelife.Components.Gen;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Application.Systems;

namespace Genelife.UnitTests.Systems;

/// <summary>
/// The needs death gate must not run for an absent (offline player's) genos: its
/// needs are frozen, so it can never be starving in the world's terms. Deaths from
/// any other cause still apply — only this gate is skipped.
/// </summary>
public class NeedsDeathSystemTests
{
    private const int Ticks = 500;

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_NeverStarvesAnAbsentGenos()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var absent = world.Create(new Alive(30), new Needs { Hunger = 0f }, new Absent(1));
        var system = new NeedsDeathSystem(world, economy);

        for (var tick = 1; tick <= Ticks; tick++)
            system.Update(tick);

        Assert.False(world.Has<Dead>(absent));
        Assert.False(economy.Life.CriticalSince.ContainsKey(absent));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Update_StillStarvesAPresentGenos()
    {
        // Control arm: the identical genos without the marker dies of starvation,
        // proving the exclusion above is the marker and not the setup.
        var world = World.Create();
        var economy = new EconomyContext(world);
        var present = world.Create(new Alive(30), new Needs { Hunger = 0f });
        var system = new NeedsDeathSystem(world, economy);

        for (var tick = 1; tick <= Ticks; tick++)
            system.Update(tick);

        Assert.True(world.Has<Dead>(present));
        Assert.Equal(DeathCause.Starvation, world.Get<Dead>(present).Cause);
    }
}
