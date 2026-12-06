using Arch.Core;
using Genelife.Api.Services;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Map;
using Genelife.Components.Player;
using Genelife.Enums;
using Genelife.Map;

namespace Genelife.UnitTests.Players;

/// <summary>
/// GLF-73 consequence (b): "where do I appear" must not become a silent property of ENROLMENT for a life
/// that is not a first life. A first life is placed at the door of the home the grant assigns; an heir is
/// a continuation — its genos is minted by <c>GenosRepository</c> (a settlement draw) and its player
/// profile already exists, so <c>PlayerOnboarding</c> never runs: no second settle-in grant, no second
/// home, and no placement at the family home. This test states that, so a later change to the
/// continuation path cannot quietly start re-granting or re-placing.
/// </summary>
public sealed class HeirSpawnTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_heir_is_not_enrolled_so_it_is_neither_re_placed_nor_re_granted()
    {
        using var engine = new SimulationEngine();
        engine.Initialize();
        engine.GeneratePopulation(60);

        var firstId = engine.EnsurePlayerGenos("heir-player");
        Assert.NotEqual(0UL, firstId);

        var world = engine.World!;
        Assert.True(engine.NetworkIds.TryGetEntity(new NetworkId(firstId), out var first));
        Assert.True(world.Has<HouseholdMember>(first));                 // the first life has a home
        var household = world.Get<HouseholdMember>(first).Household;
        var unit = world.Get<Household>(household).Unit;
        var homeDoor = world.Get<Placement>(world.Get<HousingUnit>(unit).Property).Entry;

        world.Add(first, new Dead(engine.CurrentTick, DeathCause.Age));
        engine.Economy!.Life.DeathQueue.Add(first);
        for (var i = 0; i < 100; i++)
            engine.Tick(1f / 20f);

        Assert.True(engine.Players.TryGet("heir-player", out var profile));
        Assert.True(profile.AwaitingContinuation);
        var result = engine.RespawnPlayerAsChild("heir-player");
        Assert.True(result.Success);

        Assert.True(engine.NetworkIds.TryGetEntity(new NetworkId(result.GenosNetworkId), out var heir));

        // No re-grant and no second home: enrolment did not run for this life.
        var grants = engine.Economy.Ledger.Recent(take: 100, entityId: result.GenosNetworkId)
            .Count(entry => entry.Kind == LedgerKind.Grant);
        Assert.Equal(0, grants);
        Assert.False(world.Has<PlayerHousing>(heir));

        // And it stands where the world minted it — the settlement draw — not at the family home.
        Assert.NotEqual(homeDoor, world.Get<TilePosition>(heir).Tile);

        engine.Shutdown();
    }
}
