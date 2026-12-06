using System.Text.Json;
using Arch.Core;
using Genelife.Api.Commands;
using Genelife.Api.Services;
using Genelife.Components.Employment;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Life;
using Genelife.Components.Map;
using Genelife.Components.Player;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Family;
using Genelife.Housing;
using Genelife.Map;
using Genelife.Player;
using Genelife.Social;
using Genelife.Values;

namespace Genelife.UnitTests.Players;

/// <summary>
/// GLF-69 through the action path: a movement verb whose destination cannot be routed is REFUSED with a
/// code the client renders — in the catalogue that offers it AND at submission — instead of being
/// advertised as available and answered "Walking." for a walk that will never start.
///
/// <para>A wall splits the map. The genos stands west of it; the home the grant assigned is east of it.
/// The refusal code is <c>out_of_range</c>, whose client reason is <c>not_here</c> (the same reason the
/// engine's <c>blocked</c> code maps to), so no vocabulary or vendored file changes.</para>
/// </summary>
public sealed class WalkRefusalTests
{
    private const long Tick = 500;

    private static (Arch.Core.World World, EconomyContext Economy, NetworkIdRegistry Ids, PlayerActionService Actions,
        MovementIndex Movement, Entity Genos) Build(bool walled)
    {
        var world = Arch.Core.World.Create();
        var ids = new NetworkIdRegistry();
        var economy = new EconomyContext(world, new EmploymentIndex(), clock: SimulationClock.Default);
        economy.Housing.AttachNetworkIdAllocator(entity => ids.Allocate(entity));

        var movement = new MovementIndex();
        var map = SyntheticMap(walled: walled);

        // One vacant home east of the wall (or on open ground when the map has no wall).
        var property = CreateHome(world, economy, ids);
        var genos = world.Create(
            new GenName("Player"),
            new Needs(),
            new CurrentAction(ActionType.Idle, 0f),
            new Alive(30),
            new PlayerControlled("p1"),
            new Lifecycle(LifeStage.Work, 0, 0),
            new TilePosition(new TileCoord(-10, 0)));
        world.Add(genos, ids.Allocate(genos));      // Allocate does not add the component

        // Enrolment houses the player (the GLF-61 path), so the household/unit/placement are real.
        new PlayerOnboarding(world, economy, ids, map).TryOnboard("p1", genos, Tick);
        Assert.True(world.Has<HouseholdMember>(genos));

        // GLF-73: enrolment now STANDS the life at its home's door, so a test about walking home has to
        // put the genos back on the far side of the map afterwards — that walk is what GoHome asks for.
        world.Get<TilePosition>(genos) = new TilePosition(new TileCoord(-10, 0));

        var players = new PlayerRegistry();
        players.GetOrCreate("p1", genos, 0);
        var relationships = new RelationshipIndex();
        var socialGraph = new SocialGraphService();
        var relationshipService = new RelationshipService(world, relationships)
        {
            NetworkIdAllocator = entity => ids.Allocate(entity),
            NetworkIdRemover = entity => ids.Remove(entity),
        };
        var pregnancies = new PregnancyIndex();
        pregnancies.AttachWorld(world);
        var pregnancyService = new PregnancyService(world, pregnancies)
        {
            NetworkIdAllocator = entity => ids.Allocate(entity),
            NetworkIdRemover = entity => ids.Remove(entity),
        };
        var playerRelationships = new PlayerRelationshipService(
            world, economy, players, relationships, relationshipService, socialGraph, RelationshipOptions.Default);

        var actions = new PlayerActionService(
            world,
            economy,
            ids,
            players,
            relationships,
            relationshipService,
            pregnancies,
            pregnancyService,
            RelationshipOptions.Default,
            ReproductionOptions.Default,
            playerRelationships,
            venues: null,
            venueActivities: null,
            map: map.Map,
            movementIndex: movement,
            mapVersion: () => 1);

        return (world, economy, ids, actions, movement, genos);
    }

    private static Entity CreateHome(World world, EconomyContext economy, NetworkIdRegistry ids)
    {
        HousingBootstrap.CreateProperty(world, economy, "Central", HousingTier.Basic, 1, 0.6f, 0.5f, Tick, name: "Home");
        var property = FindProperty(world, "Home");
        world.Add(property, new Placement(new TileCoord(10, 10), new Footprint(1, 1), new TileCoord(10, 10), BuildingKind.Residential));
        ids.Allocate(property);
        return property;
    }

    private static Entity FindProperty(World world, string name)
    {
        var found = Entity.Null;
        world.Query(in new QueryDescription().WithAll<Property>(),
            (Entity entity, ref Property property) =>
            {
                if (found == Entity.Null && property.Name == name) found = entity;
            });
        Assert.NotEqual(Entity.Null, found);
        return found;
    }

    private static MapContext SyntheticMap(bool walled)
    {
        var world = Arch.Core.World.Create();
        var options = new MapOptions { MapId = "walk-refusal", Width = 1024, Height = 1024, Seed = 1 };
        var grid = TileGrid.Lazy(options.Bounds,
            tile => walled && tile.X == 0 ? TileFlags.Water : TileFlags.Land);
        var generated = new GeneratedMap
        {
            Options = options,
            Tiles = grid,
            Lots = new List<MapLot>(),
            SpawnPoints = new List<TileCoord> { new(0, 0) },
            CanonicalSignature = "walk-refusal",
        };
        var map = new WorldMap();
        map.Load(generated, options.Version);
        return new MapContext(world, options, MapGenerationOptions.Default, generated, map);
    }

    private static JsonElement EmptyPayload() => JsonSerializer.SerializeToElement(new { });

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_walled_off_home_is_refused_in_the_catalogue_and_at_submission()
    {
        var (_, _, _, actions, movement, genos) = Build(walled: true);

        var offered = actions.Evaluate(genos, PlayerActionKind.GoHome, EmptyPayload(), Tick);
        Assert.False(offered.Allowed);
        Assert.Equal("out_of_range", offered.RefusalCode);

        var applied = actions.Apply("p1", genos, PlayerActionKind.GoHome, EmptyPayload(), Tick);

        Assert.False(applied.Applied);
        Assert.Equal("out_of_range", applied.Code);
        Assert.False(movement.HasRoute(genos));      // no half-started walk
        Assert.False(movement.HasPending(genos));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_reachable_home_is_offered_and_the_walk_actually_starts()
    {
        var (_, _, _, actions, movement, genos) = Build(walled: false);

        var offered = actions.Evaluate(genos, PlayerActionKind.GoHome, EmptyPayload(), Tick);
        Assert.True(offered.Allowed, offered.RefusalCode);

        var applied = actions.Apply("p1", genos, PlayerActionKind.GoHome, EmptyPayload(), Tick);

        Assert.True(applied.Applied, applied.Code);
        Assert.True(movement.HasRoute(genos));       // routed at admission, not left to a later tick
        Assert.False(movement.HasPending(genos));
    }
}
