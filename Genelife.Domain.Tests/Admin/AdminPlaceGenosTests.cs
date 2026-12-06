using System.Reflection;
using Genelife.Api.Auth;
using Genelife.Api.DTOs;
using Genelife.Api.Endpoints.Wolverine;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Components.Map;
using Genelife.Map;
using Microsoft.AspNetCore.Authorization;

namespace Genelife.UnitTests.Admin;

/// <summary>
/// GLF-88: <c>POST /api/genoses/{networkId}/position</c> — an operator places one genos on a tile.
///
/// <para><b>Two requirements make it a verb rather than a cheat.</b> The answer is <b>the tile the genos
/// actually stands on</b>, read back from the world (a caller must not be able to believe a move that did
/// not happen), and an impossible tile is <b>refused with the existing vocabulary</b> rather than silently
/// clamped — with the world untouched on every refusal path. And it is <b>admin-only</b>: the player
/// dialect has no teleport; a player walks.</para>
/// </summary>
public sealed class AdminPlaceGenosTests
{
    private const string PlayerId = "admin-place-player";

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_placement_answers_with_the_tile_the_genos_now_stands_on()
    {
        var engine = NewEngine();
        var networkId = engine.EnsurePlayerGenos(PlayerId);
        var tile = FindTile(engine, walkable: true);

        var result = engine.AdminPlaceGenos(networkId, tile);

        Assert.Equal(AdminPlaceGenosOutcome.Moved, result.Outcome);
        Assert.NotNull(result.Position);
        Assert.Equal(tile.X, result.Position!.TileX);
        Assert.Equal(tile.Y, result.Position.TileY);

        // The answer is the observed state, not an echo of the request.
        var stood = engine.ExecuteWithWorld(world =>
        {
            Assert.True(engine.NetworkIds.TryGetEntity(new NetworkId(networkId), out var genos));
            return world.Get<TilePosition>(genos).Tile;
        });
        Assert.Equal(tile, stood);

        engine.Shutdown();
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_tile_that_cannot_be_stood_on_is_refused_and_nothing_moves()
    {
        var engine = NewEngine();
        var networkId = engine.EnsurePlayerGenos(PlayerId);
        var before = engine.ExecuteWithWorld(world =>
        {
            Assert.True(engine.NetworkIds.TryGetEntity(new NetworkId(networkId), out var genos));
            return world.Get<TilePosition>(genos).Tile;
        });

        var bad = FindTile(engine, walkable: false);
        var walked = engine.AdminPlaceGenos(networkId, bad);

        Assert.Equal(AdminPlaceGenosOutcome.NotWalkable, walked.Outcome);
        Assert.Null(walked.Position);

        // Refusal must not clamp to the nearest legal tile, and must not move the life.
        var after = engine.ExecuteWithWorld(world =>
        {
            Assert.True(engine.NetworkIds.TryGetEntity(new NetworkId(networkId), out var genos));
            return world.Get<TilePosition>(genos).Tile;
        });
        Assert.Equal(before, after);

        engine.Shutdown();
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_tile_outside_the_world_is_refused_as_out_of_range()
    {
        var engine = NewEngine();
        var networkId = engine.EnsurePlayerGenos(PlayerId);
        var outside = new TileCoord(engine.MapContext!.Options.Width, engine.MapContext.Options.Height);

        var result = engine.AdminPlaceGenos(networkId, outside);

        Assert.Equal(AdminPlaceGenosOutcome.OutsideWorld, result.Outcome);
        Assert.Null(result.Position);

        engine.Shutdown();
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_unknown_genos_is_refused()
    {
        var engine = NewEngine();

        var result = engine.AdminPlaceGenos(999_999, new TileCoord(0, 0));

        Assert.Equal(AdminPlaceGenosOutcome.GenosNotFound, result.Outcome);

        engine.Shutdown();
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_verb_is_admin_only_never_a_player_action()
    {
        // The capability must not become a player verb: the dialect has no teleport (GLF-85 is the walk).
        var method = typeof(GenosEndpoints).GetMethod(nameof(GenosEndpoints.PlaceGenos));
        Assert.NotNull(method);
        var authorize = method!.GetCustomAttributes<AuthorizeAttribute>().SingleOrDefault();
        Assert.NotNull(authorize);
        Assert.Equal(AuthPolicies.Admin, authorize!.Policy);
    }

    private static SimulationEngine NewEngine()
    {
        var engine = new SimulationEngine();
        engine.Initialize();
        engine.GeneratePopulation(20);
        return engine;
    }

    /// <summary>Finds an in-bounds tile that is (or is not) walkable — the world is generated, so ask it.</summary>
    private static TileCoord FindTile(SimulationEngine engine, bool walkable)
    {
        var map = engine.MapContext!.Map;
        var bounds = engine.MapContext.Options.Bounds;
        for (var y = bounds.MinY; y <= bounds.MaxY; y++)
        for (var x = bounds.MinX; x <= bounds.MaxX; x++)
        {
            var tile = new TileCoord(x, y);
            if (map.IsWalkable(tile) == walkable)
                return tile;
        }
        throw new InvalidOperationException($"No {(walkable ? "walkable" : "unwalkable")} tile in this world.");
    }
}
