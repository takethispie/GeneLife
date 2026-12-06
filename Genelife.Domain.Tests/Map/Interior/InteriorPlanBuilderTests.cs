using System.Text.Json;
using Genelife.Api.Commands;
using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Genelife.Enums;
using Genelife.Map;

namespace Genelife.UnitTests.Map.Interior;

/// <summary>
/// The interior plan read model (track-05 interiors spec §1, §3, §6; GLF-7).
///
/// <para>
/// What is pinned: the nine room types closed, the programme arithmetic with its caps, bedrooms following the
/// <b>unit</b> and never the footprint, <c>roomId</c> stability, three occupancy states and no fourth,
/// <c>specHash</c> covering structure only, and an empty <c>affordances[]</c> being geometry rather than a
/// hole.
/// </para>
/// </summary>
public class InteriorPlanBuilderTests
{
    private static InteriorPlanSource Residential(int width, int height, int capacity, int revision = 1) =>
        new(100, BuildingKind.Residential, width, height, revision,
            UnitNetworkId: 900, UnitTier: HousingTier.Basic, UnitCapacity: capacity);

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Every_room_type_is_one_of_the_nine()
    {
        foreach (var kind in Enum.GetValues<BuildingKind>())
        {
            var plan = InteriorPlanBuilder.Build(
                new InteriorPlanSource(1, kind, 64, 64, Revision: 3));

            Assert.All(plan.Rooms, room => Assert.Contains(room.RoomType, InteriorPlanBuilder.RoomTypes));
        }
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_home_is_hall_living_kitchen_bath_bedroom_in_that_order()
    {
        var plan = InteriorPlanBuilder.Build(Residential(20, 20, capacity: 2));

        Assert.Equal(
            new[] { "hall", "living", "kitchen", "bath", "bedroom" },
            plan.Rooms.Select(room => room.RoomType));
        Assert.Equal(900UL, plan.UnitNetworkId);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Bedrooms_follow_the_unit_not_the_footprint()
    {
        // Same footprint, two different units: the room list follows the unit that is rented, not the
        // block's area (§1.1). A 20-tile home with a capacity-3 unit has two bedrooms; capacity 2 has one.
        var small = InteriorPlanBuilder.Build(Residential(20, 20, capacity: 2));
        var large = InteriorPlanBuilder.Build(Residential(20, 20, capacity: 3));

        Assert.Single(small.Rooms, room => room.RoomType == "bedroom");
        Assert.Equal(2, large.Rooms.Count(room => room.RoomType == "bedroom"));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_repeated_room_follows_the_footprint_and_respects_its_cap()
    {
        // Office base is hall, storeroom, office; extra = clamp((area − 20) / 40, 0, cap − 1) and cap is 4,
        // so an 180-tile office repeats the office 3 times and a 600-tile one still 3 — the cap holds.
        var medium = InteriorPlanBuilder.Build(new InteriorPlanSource(1, BuildingKind.Office, 20, 9, 1));
        var huge = InteriorPlanBuilder.Build(new InteriorPlanSource(1, BuildingKind.Office, 60, 10, 1));

        Assert.Equal(4, medium.Rooms.Count(room => room.RoomType == "office"));
        Assert.Equal(4, huge.Rooms.Count(room => room.RoomType == "office"));
        Assert.Equal("hall", medium.Rooms[0].RoomType);
        Assert.Equal("storeroom", medium.Rooms[1].RoomType);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Room_ids_are_stable_and_indexed_in_programme_order()
    {
        var plan = InteriorPlanBuilder.Build(new InteriorPlanSource(1, BuildingKind.School, 40, 20, 2));

        for (var index = 0; index < plan.Rooms.Count; index++)
        {
            var room = plan.Rooms[index];
            Assert.Equal(index, room.Order);
            Assert.Equal($"room:{room.RoomType}:{index}", room.RoomId);
        }

        // The same facts give the same ids; a client cache can match a room across a refresh.
        var again = InteriorPlanBuilder.Build(new InteriorPlanSource(1, BuildingKind.School, 40, 20, 2));
        Assert.Equal(plan.Rooms.Select(room => room.RoomId), again.Rooms.Select(room => room.RoomId));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_object_with_no_evaluable_affordance_is_geometry_not_a_hole()
    {
        // §2 rule: an object is published only when the server can evaluate an affordance — and when it
        // cannot, the object is still drawn as geometry with an empty list. It is not omitted and no
        // affordance is invented to fill it.
        var plan = InteriorPlanBuilder.Build(Residential(20, 20, capacity: 2));

        var kitchen = Assert.Single(plan.Rooms, room => room.RoomType == "kitchen");
        var table = Assert.Single(kitchen.Objects, obj => obj.ObjectType == "table");

        Assert.Empty(table.Affordances);
        Assert.Contains(kitchen.Objects, obj => obj.ObjectType == "larder");
        Assert.All(kitchen.Objects, obj => Assert.Empty(obj.Affordances));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Occupancy_is_occupied_head_first_when_the_unit_has_a_household()
    {
        var occupants = new List<InteriorOccupantDto>
        {
            new(9001, "Wren", "Head"),
            new(9002, "Sam", "Partner"),
            new(9003, "Ada", "Child")
        };

        var plan = InteriorPlanBuilder.Build(new InteriorPlanSource(
            100, BuildingKind.Residential, 20, 20, 1,
            UnitNetworkId: 900, UnitTier: HousingTier.Basic, UnitCapacity: 3,
            Occupants: occupants));

        Assert.NotNull(plan.Occupancy);
        Assert.Equal("occupied", plan.Occupancy!.State);
        Assert.Equal(new ulong[] { 9001, 9002, 9003 }, plan.Occupancy.Occupants.Select(member => member.GenosNetworkId));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_vacant_dwelling_is_vacant_never_zero_residents()
    {
        var plan = InteriorPlanBuilder.Build(Residential(20, 20, capacity: 2));

        Assert.NotNull(plan.Occupancy);
        Assert.Equal("vacant", plan.Occupancy!.State);
        Assert.Empty(plan.Occupancy.Occupants);
        Assert.NotEqual("0 residents", plan.Occupancy.State);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_non_dwelling_has_no_occupancy_field_at_all()
    {
        // Not an empty list, not a zero, not a placeholder: the field is null, which is the third state.
        foreach (var kind in new[] { BuildingKind.Office, BuildingKind.School, BuildingKind.Store, BuildingKind.Civic })
        {
            var plan = InteriorPlanBuilder.Build(new InteriorPlanSource(1, kind, 40, 40, 1));

            Assert.Null(plan.Occupancy);
            Assert.Null(plan.UnitNetworkId);
        }
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_store_venue_binds_its_table_to_the_shopfloor_not_to_a_venue_room()
    {
        // God's ruling 2026-12-04: venue furniture binds to the host building's PUBLIC room among the nine
        // the programme already produces — Store -> shopfloor. No tenth room type, no "venue" room.
        var plan = InteriorPlanBuilder.Build(new InteriorPlanSource(
            1, BuildingKind.Store, 20, 1, 1, IsVenue: true,
            VenueActivities: new[] { "ShareMeal", "Talk", "Sit" }));

        var shopfloor = Assert.Single(plan.Rooms, room => room.RoomType == "shopfloor");
        var table = Assert.Single(shopfloor.Objects, obj => obj.ObjectType == "table");
        Assert.NotEmpty(table.Affordances);
        Assert.Contains(table.Affordances, affordance => affordance.AffordanceId == "share-meal");
        Assert.Contains(table.Affordances, affordance => affordance.AffordanceId == "talk");
        Assert.All(table.Affordances, affordance =>
            Assert.Equal(PlayerActionKind.PerformVenueActivity.ToString(), affordance.ActionKind));
        Assert.DoesNotContain(plan.Rooms, room => room.RoomType == "venue");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_civic_venue_binds_its_bench_to_the_hall()
    {
        var plan = InteriorPlanBuilder.Build(new InteriorPlanSource(
            1, BuildingKind.Civic, 40, 20, 1, IsVenue: true,
            VenueActivities: new[] { "Sit", "Talk", "ShareMeal", "Cheer" }));

        var hall = Assert.Single(plan.Rooms, room => room.RoomType == "hall");
        var bench = Assert.Single(hall.Objects, obj => obj.ObjectType == "bench");
        Assert.Contains(bench.Affordances, affordance => affordance.AffordanceId == "sit");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_venue_on_a_host_with_no_public_floor_publishes_no_venue_furniture()
    {
        // An office or school has no public floor: the fact is that there is nowhere to put the furniture,
        // so the object is absent rather than relocated into a room that is not its host.
        foreach (var kind in new[] { BuildingKind.Office, BuildingKind.School })
        {
            var plan = InteriorPlanBuilder.Build(new InteriorPlanSource(
                1, kind, 40, 20, 1, IsVenue: true));

            Assert.DoesNotContain(plan.Rooms.SelectMany(room => room.Objects),
                obj => obj.ObjectType is "table" or "bench");
        }
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_non_venue_gets_no_venue_furniture()
    {
        var plan = InteriorPlanBuilder.Build(new InteriorPlanSource(1, BuildingKind.Store, 40, 20, 1));

        Assert.DoesNotContain(plan.Rooms.SelectMany(room => room.Objects),
            obj => obj.ObjectType == "table" && obj.Affordances.Count > 0);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_shelter_with_no_play_game_publishes_no_play_game_tag()
    {
        // GLF-36: what a venue offers is the intersection of its mask and the bound object's affordances.
        // A shelter's mask is sit/talk/share-meal/cheer — publishing play-game would be a tag the catalogue
        // always refuses, an invented verb one step out.
        var plan = InteriorPlanBuilder.Build(new InteriorPlanSource(
            1, BuildingKind.Civic, 40, 20, 1, IsVenue: true,
            VenueActivities: new[] { "Sit", "Talk", "ShareMeal", "Cheer" }));

        var bench = Assert.Single(
            Assert.Single(plan.Rooms, room => room.RoomType == "hall").Objects,
            obj => obj.ObjectType == "bench");

        Assert.DoesNotContain(bench.Affordances, affordance => affordance.AffordanceId == "play-game");
        Assert.Contains(bench.Affordances, affordance => affordance.AffordanceId == "sit");
        Assert.Contains(bench.Affordances, affordance => affordance.AffordanceId == "cheer");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_cafe_with_share_meal_publishes_it()
    {
        var plan = InteriorPlanBuilder.Build(new InteriorPlanSource(
            1, BuildingKind.Store, 20, 1, 1, IsVenue: true,
            VenueActivities: new[] { "ShareMeal", "Talk" }));

        var table = Assert.Single(
            Assert.Single(plan.Rooms, room => room.RoomType == "shopfloor").Objects,
            obj => obj.ObjectType == "table");

        Assert.Contains(table.Affordances, affordance => affordance.AffordanceId == "share-meal");
        Assert.Contains(table.Affordances, affordance => affordance.AffordanceId == "talk");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_dwelling_publishes_the_pantry_that_is_already_persisted()
    {
        // GLF-19: HouseholdPantry is persisted but was published nowhere, so a home's larder had no
        // affordance. The plan now carries the facts, and the item ids ConsumeItem accepts — never a copy
        // of the catalog's price table.
        var plan = InteriorPlanBuilder.Build(new InteriorPlanSource(
            100, BuildingKind.Residential, 20, 20, 1,
            UnitNetworkId: 900, UnitTier: HousingTier.Basic, UnitCapacity: 2,
            Pantry: new InteriorPantryDto(3, 1, new[] { "food", "household-goods" })));

        Assert.NotNull(plan.Pantry);
        Assert.Equal(3, plan.Pantry!.FoodUnits);
        Assert.Equal(1, plan.Pantry.HouseholdGoods);
        Assert.Equal(new[] { "food", "household-goods" }, plan.Pantry.ItemIds);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_non_dwelling_publishes_no_pantry()
    {
        // A shop has no household and no larder: no field at all, like occupancy.
        var plan = InteriorPlanBuilder.Build(new InteriorPlanSource(100, BuildingKind.Office, 20, 20, 1));

        Assert.Null(plan.Pantry);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_store_publishes_its_shelf_in_catalog_order()
    {
        // GLF-19 / G-5: store stock was admin-only, so the shopfloor's shelf and counter were inert.
        // One row per catalog item, catalog order, the persisted stock and price.
        var plan = InteriorPlanBuilder.Build(new InteriorPlanSource(
            100, BuildingKind.Store, 20, 1, 1, IsVenue: true,
            VenueActivities: new[] { "ShareMeal", "Talk" },
            Shop: new InteriorShopDto(100, new[]
            {
                new InteriorShopItemDto("bread", 6, 6),
                new InteriorShopItemDto("rice", 4, 4)
            })));

        Assert.NotNull(plan.Shop);
        Assert.Equal(100UL, plan.Shop!.StoreNetworkId);
        Assert.Equal(new[] { "bread", "rice" }, plan.Shop.Items.Select(item => item.CatalogItemId));
        Assert.Equal(6, plan.Shop.Items[0].Stock);
        Assert.Equal(6, plan.Shop.Items[0].PriceCents);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_building_that_is_not_a_store_publishes_no_shelf()
    {
        var plan = InteriorPlanBuilder.Build(new InteriorPlanSource(100, BuildingKind.Civic, 20, 20, 1));

        Assert.Null(plan.Shop);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Pantry_and_stock_never_move_the_spec_hash()
    {
        // The read rides beside the plan: a shop sale or a meal must not look like a new world, or every
        // save after a purchase would thrash the cache (§6).
        var shop = new InteriorShopDto(100, new[] { new InteriorShopItemDto("bread", 6, 6) });
        var pantry = new InteriorPantryDto(3, 1, new[] { "food", "household-goods" });

        var bare = InteriorPlanBuilder.Build(Residential(20, 20, capacity: 2, revision: 7));
        var stocked = InteriorPlanBuilder.Build(new InteriorPlanSource(
            100, BuildingKind.Residential, 20, 20, 7,
            UnitNetworkId: 900, UnitTier: HousingTier.Basic, UnitCapacity: 2,
            Pantry: pantry));
        var store = InteriorPlanBuilder.Build(new InteriorPlanSource(
            100, BuildingKind.Store, 40, 20, 7, Shop: shop));
        var emptyStore = InteriorPlanBuilder.Build(new InteriorPlanSource(
            100, BuildingKind.Store, 40, 20, 7));

        Assert.Equal(bare.SpecHash, stocked.SpecHash);
        Assert.Equal(emptyStore.SpecHash, store.SpecHash);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void SpecHash_covers_structure_and_never_household_state()
    {
        var a = InteriorPlanBuilder.Build(Residential(20, 20, capacity: 2, revision: 7));
        var sameFacts = InteriorPlanBuilder.Build(Residential(20, 20, capacity: 2, revision: 7));

        Assert.Equal(a.SpecHash, sameFacts.SpecHash);

        // A new revision, a different unit, a different footprint or capacity is a new plan.
        Assert.NotEqual(a.SpecHash, InteriorPlanBuilder.Build(Residential(20, 20, 2, revision: 8)).SpecHash);
        Assert.NotEqual(a.SpecHash, InteriorPlanBuilder.Build(Residential(24, 20, 2, revision: 7)).SpecHash);
        Assert.NotEqual(a.SpecHash, InteriorPlanBuilder.Build(new InteriorPlanSource(
            100, BuildingKind.Residential, 20, 20, 7, UnitNetworkId: 901,
            UnitTier: HousingTier.Basic, UnitCapacity: 2)).SpecHash);
        Assert.NotEqual(a.SpecHash, InteriorPlanBuilder.Build(Residential(20, 20, capacity: 3, revision: 7)).SpecHash);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Occupants_do_not_move_the_spec_hash()
    {
        // The one that would thrash the cache: a household moving in or out must not look like a new world.
        var empty = InteriorPlanBuilder.Build(Residential(20, 20, capacity: 2));
        var lived = InteriorPlanBuilder.Build(new InteriorPlanSource(
            100, BuildingKind.Residential, 20, 20, 1,
            UnitNetworkId: 900, UnitTier: HousingTier.Basic, UnitCapacity: 2,
            Occupants: new List<InteriorOccupantDto> { new(9001, "Wren", "Head") }));

        Assert.Equal(empty.SpecHash, lived.SpecHash);
        Assert.NotEqual(empty.Occupancy!.State, lived.Occupancy!.State);
    }

    // ---- GLF-40: the three bindings that carry a wire action -------------------------------------------

    private static InteriorPlanSource Home(InteriorPantryDto? pantry) => new(
        100, BuildingKind.Residential, 20, 20, 1,
        UnitNetworkId: 900, UnitTier: HousingTier.Basic, UnitCapacity: 2, Pantry: pantry);

    private static string TargetJson(InteriorAffordanceDto affordance) =>
        JsonSerializer.Serialize(affordance.Target);

    private static int CountTags(InteriorPlanDto plan) =>
        plan.Rooms.SelectMany(room => room.Objects).Sum(obj => obj.Affordances.Count);

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_home_table_carries_eat_at_bound_to_food_the_pantry_can_serve()
    {
        // GLF-40: a home's table offers the meal it would actually commit — ConsumeItem of the pantry's food
        // id — and the target is the payload the catalogue evaluates, not a hint. Both the living and the
        // kitchen table are home tables (spec §2's table row).
        var plan = InteriorPlanBuilder.Build(
            Home(new InteriorPantryDto(3, 1, new[] { "food", "household-goods" })));

        var tables = plan.Rooms.SelectMany(room => room.Objects)
            .Where(obj => obj.ObjectType == "table")
            .ToList();

        Assert.Equal(2, tables.Count);
        Assert.All(tables, table =>
        {
            var eatAt = Assert.Single(table.Affordances);
            Assert.Equal("eat-at", eatAt.AffordanceId);
            Assert.Equal(PlayerActionKind.ConsumeItem.ToString(), eatAt.ActionKind);
            Assert.Contains("\"catalogItemId\":\"food\"", TargetJson(eatAt));
            Assert.Contains("\"quantity\":1", TargetJson(eatAt));
        });
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_empty_larder_publishes_no_eat_at_and_household_goods_are_not_eaten()
    {
        // A tag the pantry cannot satisfy is an invented verb: with no food, the table shows geometry. And
        // household goods are a pantry line, never a meal.
        var plan = InteriorPlanBuilder.Build(
            Home(new InteriorPantryDto(0, 4, new[] { "food", "household-goods" })));

        Assert.All(plan.Rooms.SelectMany(room => room.Objects), obj => Assert.Empty(obj.Affordances));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Read_stock_is_a_read_and_never_a_tag()
    {
        // GLF-40 ruling 3: read-stock has no PlayerActionKind, so it is rendered by the client off `Pantry`
        // and never published as an affordance. The larder stays geometry.
        var plan = InteriorPlanBuilder.Build(
            Home(new InteriorPantryDto(3, 1, new[] { "food", "household-goods" })));

        var larder = Assert.Single(
            Assert.Single(plan.Rooms, room => room.RoomType == "kitchen").Objects,
            obj => obj.ObjectType == "larder");

        Assert.Empty(larder.Affordances);
        Assert.DoesNotContain(
            plan.Rooms.SelectMany(room => room.Objects).SelectMany(obj => obj.Affordances),
            affordance => affordance.AffordanceId.Contains("read-stock", StringComparison.Ordinal) ||
                          affordance.ActionKind is null);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_store_counter_carries_buy_for_stocked_rows_only()
    {
        var plan = InteriorPlanBuilder.Build(new InteriorPlanSource(
            100, BuildingKind.Store, 20, 1, 1,
            Shop: new InteriorShopDto(100, new[]
            {
                new InteriorShopItemDto("bread", 6, 6),
                new InteriorShopItemDto("rice", 0, 4)
            })));

        var shopfloor = Assert.Single(plan.Rooms, room => room.RoomType == "shopfloor");

        var counter = Assert.Single(shopfloor.Objects, obj => obj.ObjectType == "counter");
        var buy = Assert.Single(counter.Affordances);
        Assert.Equal("buy", buy.AffordanceId);
        Assert.Equal(PlayerActionKind.BuyItem.ToString(), buy.ActionKind);
        Assert.Contains("\"storeNetworkId\":100", TargetJson(buy));
        Assert.Contains("\"catalogItemId\":\"bread\"", TargetJson(buy));

        // The shelf's affordance is `browse` — a read with no action — so it carries no tag at all, and the
        // unsold row offers no `buy` it could only refuse.
        Assert.Empty(Assert.Single(shopfloor.Objects, obj => obj.ObjectType == "shelf").Affordances);
        Assert.DoesNotContain(counter.Affordances,
            affordance => affordance.AffordanceId.Contains("rice", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_empty_shelf_publishes_no_buy()
    {
        var plan = InteriorPlanBuilder.Build(new InteriorPlanSource(
            100, BuildingKind.Store, 20, 1, 1,
            Shop: new InteriorShopDto(100, Array.Empty<InteriorShopItemDto>())));

        Assert.All(plan.Rooms.SelectMany(room => room.Objects), obj => Assert.Empty(obj.Affordances));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_tag_id_is_unique_on_the_object_that_carries_it()
    {
        // Two stocked rows on one counter would otherwise be two tags with the same id: indistinguishable to
        // the client, and each one a distinct wire payload.
        var plan = InteriorPlanBuilder.Build(new InteriorPlanSource(
            100, BuildingKind.Store, 20, 1, 1, IsVenue: true,
            VenueActivities: new[] { "ShareMeal", "Talk" },
            Shop: new InteriorShopDto(100, new[]
            {
                new InteriorShopItemDto("bread", 6, 6),
                new InteriorShopItemDto("rice", 4, 4)
            })));

        foreach (var obj in plan.Rooms.SelectMany(room => room.Objects))
            Assert.Equal(
                obj.Affordances.Count,
                obj.Affordances.Select(affordance => affordance.AffordanceId).Distinct().Count());

        var shopfloor = Assert.Single(plan.Rooms, room => room.RoomType == "shopfloor");
        var counter = Assert.Single(shopfloor.Objects, obj => obj.ObjectType == "counter");
        Assert.Equal(new[] { "buy:bread", "buy:rice" },
            counter.Affordances.Select(affordance => affordance.AffordanceId));

        // A café's table is a venue table, not a home one: activities, never eat-at.
        var table = Assert.Single(shopfloor.Objects, obj => obj.ObjectType == "table");
        Assert.Equal(new[] { "share-meal", "talk" },
            table.Affordances.Select(affordance => affordance.AffordanceId));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_affordances_never_move_the_spec_hash()
    {
        // A meal eaten moves what the objects offer, never the plan: the tags ride under a stable hash like
        // the pantry itself, so a client must refresh on the payload and not only on the hash.
        var pantry = new InteriorPantryDto(3, 1, new[] { "food", "household-goods" });
        var stocked = InteriorPlanBuilder.Build(Home(pantry));
        var bare = InteriorPlanBuilder.Build(Home(null));

        Assert.Equal(bare.SpecHash, stocked.SpecHash);
        Assert.Equal(0, CountTags(bare));
        Assert.Equal(2, CountTags(stocked));
    }
}
