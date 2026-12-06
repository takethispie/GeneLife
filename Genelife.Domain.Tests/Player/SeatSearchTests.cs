using Arch.Core;
using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Genelife.Components.Company;
using Genelife.Components.Employment;
using Genelife.Components.Map;
using Genelife.Enums;
using Genelife.Map;
using Genelife.Values;

namespace Genelife.UnitTests.Players;

/// <summary>
/// GLF-73, god's clause: after a fresh enrolment the player is either employed, or the surface says
/// with a number why no seat was reachable/available. <c>not_employed</c> on every verb is a refusal
/// without a reason, and a rollback that leaves a player unemployed and uninformed is a shrug.
///
/// <para>These pin <see cref="SeatMarket"/> — the fact <c>/api/player/me</c> publishes on an
/// unemployed adult's <c>Employment.SeatSearch</c>. The distance is a STRAIGHT LINE (a lower bound on
/// the walk), so no test here claims a route; the routed number is the command's when the player applies.</para>
/// </summary>
public sealed class SeatSearchTests
{
    private const long Tick = 200;
    private const int Budget = PlayerOnboarding.WalkBudgetTiles;   // 512

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void No_tile_to_measure_from_publishes_nothing()
    {
        var world = World.Create();
        var office = CreateOffice(world, new TileCoord(10, 10));

        // A distance without an origin would be a fiction: absent, not a sentinel.
        Assert.Null(SeatMarket.Snapshot(world).Describe(from: null, Budget));
        Assert.NotEqual(Entity.Null, office);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_town_with_no_posting_has_nothing_to_offer()
    {
        var world = World.Create();
        CreateOffice(world, new TileCoord(10, 10));

        var search = SeatMarket.Snapshot(world).Describe(new TileCoord(0, 0), Budget);

        Assert.NotNull(search);
        Assert.Equal(SeatSearchOutcomes.NoOpenings, search!.Outcome);
        Assert.Equal(0, search.Postings);
        Assert.Equal(0, search.Openings);
        Assert.Equal(0, search.NearOpenings);
        Assert.Equal(-1, search.NearestTilesStraightLine);   // -1: no door to walk to
        Assert.Equal(Budget, search.WalkBudgetTiles);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_near_office_with_capacity_is_an_opening_inside_the_budget()
    {
        var world = World.Create();
        var office = CreateOffice(world, new TileCoord(100, 100), capacity: 3);
        CreatePosting(world, office, seats: 1);

        var search = SeatMarket.Snapshot(world).Describe(new TileCoord(0, 0), Budget);

        Assert.NotNull(search);
        // 1 reserved seat + the office's 2 spare = 3 seats that could be filled.
        Assert.Equal(1, search!.Postings);
        Assert.Equal(3, search.Openings);
        Assert.Equal(200, search.NearestTilesStraightLine);        // |100| + |100|
        Assert.Equal(3, search.NearOpenings);                      // 200 <= 512
        Assert.Equal(SeatSearchOutcomes.Near, search.Outcome);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_far_office_is_counted_but_is_not_near()
    {
        var world = World.Create();
        var office = CreateOffice(world, new TileCoord(400, 400), capacity: 3);
        CreatePosting(world, office, seats: 1);

        var search = SeatMarket.Snapshot(world).Describe(new TileCoord(0, 0), Budget);

        Assert.NotNull(search);
        Assert.Equal(3, search!.Openings);                         // the town has seats ...
        Assert.Equal(0, search.NearOpenings);                      // ... none of them walkable
        Assert.Equal(800, search.NearestTilesStraightLine);
        Assert.Equal(SeatSearchOutcomes.NoneNear, search.Outcome);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_full_office_with_no_open_seat_is_no_opening()
    {
        var world = World.Create();
        var office = CreateOffice(world, new TileCoord(10, 10), capacity: 2);
        // The desk is taken and the posting has no reserved seat left to hand out.
        world.Create(new Employee(world.Get<Office>(office).Company, office, "Engineer", Money.FromUnits(900m)));
        world.Create(new Employee(world.Get<Office>(office).Company, office, "Engineer", Money.FromUnits(900m)));
        CreatePosting(world, office, seats: 0);

        var search = SeatMarket.Snapshot(world).Describe(new TileCoord(0, 0), Budget);

        Assert.NotNull(search);
        Assert.Equal(1, search!.Postings);
        Assert.Equal(0, search.Openings);
        Assert.Equal(SeatSearchOutcomes.NoOpenings, search.Outcome);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Spare_capacity_is_counted_once_per_office_not_once_per_posting()
    {
        var world = World.Create();
        var office = CreateOffice(world, new TileCoord(10, 10), capacity: 5);
        // Two adverts, no reserved seats: five desks, not ten.
        CreatePosting(world, office, seats: 0);
        CreatePosting(world, office, seats: 0);

        var search = SeatMarket.Snapshot(world).Describe(new TileCoord(0, 0), Budget);

        Assert.NotNull(search);
        Assert.Equal(2, search!.Postings);
        Assert.Equal(5, search.Openings);
        Assert.Equal(5, search.NearOpenings);
        Assert.Equal(SeatSearchOutcomes.Near, search.Outcome);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_office_with_no_door_has_seats_but_no_walk()
    {
        var world = World.Create();
        var office = world.Create(new Office("Nowhere office", world.Create(new CompanyName("Nowhere")), capacity: 3));
        CreatePosting(world, office, seats: 1);

        var search = SeatMarket.Snapshot(world).Describe(new TileCoord(0, 0), Budget);

        Assert.NotNull(search);
        Assert.Equal(3, search!.Openings);
        Assert.Equal(0, search.NearOpenings);
        Assert.Equal(-1, search.NearestTilesStraightLine);
        Assert.Equal(SeatSearchOutcomes.NoneNear, search.Outcome);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Near_is_a_straight_line_and_never_promises_a_route()
    {
        // GLF-79: `near` is a distance fact. This world has no map at all — so no route to the office
        // exists, by construction — and the market still reports `near`, because the count is arithmetic.
        // Two consequences unreachable from here: ApplyForJob requires arrival ("Walk to the office
        // entrance first") and no catalogue verb walks a life to an office, so a player in this state
        // cannot take the work. The client must phrase "there is work within reach", never "apply"; if a
        // movement verb to a chosen building ever lands, SeatSearchOutcomes.Near's sentence is the thing
        // to change.
        var world = World.Create();
        var office = CreateOffice(world, new TileCoord(100, 100), capacity: 3);
        CreatePosting(world, office, seats: 1);

        var search = SeatSearchReadModelFor(world);

        Assert.NotNull(search);
        Assert.Equal(200, search!.NearestTilesStraightLine);
        Assert.Equal(SeatSearchOutcomes.Near, search.Outcome);
        Assert.True(search.NearOpenings > 0);
    }

    // ── fixtures ────────────────────────────────────────────────────────────────────────────────

    /// <summary>A market measured from the origin — the shape the read model is given.</summary>
    private static PlayerSeatSearchStatus? SeatSearchReadModelFor(World world) =>
        SeatMarket.Snapshot(world).Describe(new TileCoord(0, 0), Budget);

    private static Entity CreateOffice(World world, TileCoord entry, int capacity = 10)
    {
        var company = world.Create(new CompanyName($"Co {entry.X},{entry.Y}"));
        var office = world.Create(new Office("office", company, capacity));
        world.Add(office, new Placement(entry, new Footprint(1, 1), entry, BuildingKind.Office));
        return office;
    }

    private static Entity CreatePosting(World world, Entity office, int seats)
    {
        var company = world.Get<Office>(office).Company;
        var posting = world.Create(new JobPosting(
            company, office, "Engineer", Money.FromUnits(900m), Skill.None,
            openSeats: seats, totalSeats: seats, Tick));
        for (var i = 0; i < seats; i++)
            world.Create(new OpenPosition(posting));
        return posting;
    }
}
