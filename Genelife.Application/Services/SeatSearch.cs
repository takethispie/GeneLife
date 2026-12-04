using Arch.Core;
using Genelife.Api.DTOs;
using Genelife.Components.Company;
using Genelife.Components.Employment;
using Genelife.Components.Map;
using Genelife.Economy;
using Genelife.Map;

namespace Genelife.Api.Services;

/// <summary>
/// The one definition of "this posting can take one more hire", shared by enrolment's seat hunt
/// (<see cref="PlayerOnboarding"/>) and the <see cref="PlayerSeatSearchStatus"/> fact published on
/// <c>/api/player/me</c> (GLF-73). A posting qualifies through either arm enrolment hires through:
/// a real open seat already reserved for it, or spare capacity in its office a seat can be reserved
/// from. Two callers, one rule — a read model that disagreed with the hire would be a new lie.
/// </summary>
internal static class SeatAvailability
{
    /// <summary>The postings that currently have a real <see cref="OpenPosition"/> seat entity.</summary>
    public static HashSet<Entity> PostingsWithASeat(World world)
    {
        var withSeat = new HashSet<Entity>();
        world.Query(in new QueryDescription().WithAll<OpenPosition>(),
            (Entity entity, ref OpenPosition seat) => withSeat.Add(seat.Posting));
        return withSeat;
    }

    /// <summary>
    /// An open seat already reserved for this posting. Taken as it is: enrolment hires through it
    /// without reserving anything new (that is a world where someone has left, or a seat it reserved).
    /// </summary>
    public static bool HasOpenSeat(in JobPosting posting, Entity postingEntity, HashSet<Entity> withSeat) =>
        !posting.IsClosed && posting.OpenSeats > 0 && withSeat.Contains(postingEntity);

    /// <summary>
    /// The office still has capacity to reserve one more seat on this posting: the office exists, is not
    /// closed, and <see cref="OfficeSeatAccounting.AvailableSeats"/> says a seat fits.
    ///
    /// <para><b>Cost.</b> <see cref="OfficeSeatAccounting.AvailableSeats"/> is O(employees + seats), so
    /// this is a per-posting call for a one-off enrolment, never for a polled read — <see cref="SeatMarket"/>
    /// folds the same arithmetic into one pass instead.</para>
    /// </summary>
    public static bool CanReserve(World world, JobPosting posting) =>
        posting.Office != Entity.Null &&
        world.IsAlive(posting.Office) &&
        world.Has<Office>(posting.Office) &&
        !world.Get<Office>(posting.Office).IsClosed &&
        OfficeSeatAccounting.AvailableSeats(world, posting.Office) > 0;

    /// <summary>Either arm — what both callers mean by "an opening".</summary>
    public static bool CanTakeHire(
        World world, Entity postingEntity, in JobPosting posting, HashSet<Entity> withSeat) =>
        HasOpenSeat(posting, postingEntity, withSeat) || CanReserve(world, posting);
}

/// <summary>
/// The town's job market as one snapshot: how many adverts, how many seats can be filled, and where the
/// doors are. Built once per request (and once for a whole admin page of lives) so that
/// <see cref="Describe"/> is arithmetic per life rather than a world scan per life.
///
/// <para><b>Seats, not postings.</b> A posting is a job advert; a seat is a place at a desk. The live
/// defect (GLF-73) was a player with none of the latter while the town had plenty of the former, so the
/// count that matters is seats — an existing open seat plus the spare capacity its office could reserve
/// from, counted once per office because that capacity is shared by every posting the office has.</para>
///
/// <para><b>What it does not judge.</b> Whether a company can <i>pay</i> the recruitment fee is
/// <c>HiringSystem</c>'s rule and is not restated here: applying answers that, with the company's own
/// refusal. This counts where the work is, not who would take the player today.</para>
///
/// <para><b>Cost.</b> Three passes at snapshot time (postings, employees, reserved seats) — never
/// <see cref="OfficeSeatAccounting.AvailableSeats"/> per posting, the O(postings x seats) shape that once
/// froze the clock. <see cref="Describe"/> then touches only the offices that hold seats.</para>
/// </summary>
public sealed class SeatMarket
{
    private readonly int postings;
    private readonly (TileCoord Door, int Seats)[] doors;

    private SeatMarket(int postings, int openings, (TileCoord, int)[] doors)
    {
        this.postings = postings;
        Openings = openings;
        this.doors = doors;
    }

    /// <summary>Every <c>JobPosting</c> in the world, open or closed.</summary>
    public int Postings => postings;

    /// <summary>Seats that can be filled right now: existing open seats plus reserve-able office capacity.</summary>
    public int Openings { get; }

    /// <summary>
    /// One pass over postings, employees and reserved seats. Every count below is derived from this
    /// snapshot and not from the live world, so two lives described from one snapshot see one town.
    /// </summary>
    public static SeatMarket Snapshot(World world)
    {
        var postings = 0;
        var officesThatAdvertise = new HashSet<Entity>();
        world.Query(in new QueryDescription().WithAll<JobPosting>(),
            (Entity entity, ref JobPosting posting) =>
            {
                postings++;
                if (posting.Office != Entity.Null && world.IsAlive(posting.Office))
                    officesThatAdvertise.Add(posting.Office);
            });

        var employeesByOffice = new Dictionary<Entity, int>();
        world.Query(in new QueryDescription().WithAll<Employee>(),
            (ref Employee employee) =>
                employeesByOffice[employee.Office] = employeesByOffice.GetValueOrDefault(employee.Office) + 1);

        var reservedByOffice = new Dictionary<Entity, int>();
        world.Query(in new QueryDescription().WithAll<OpenPosition>(),
            (ref OpenPosition seat) =>
            {
                if (!world.TryGet<JobPosting>(seat.Posting, out var posting) || posting.IsClosed)
                    return;
                reservedByOffice[posting.Office] = reservedByOffice.GetValueOrDefault(posting.Office) + 1;
            });

        var openings = 0;
        var doors = new List<(TileCoord, int)>();
        foreach (var office in officesThatAdvertise)
        {
            if (!world.IsAlive(office) || !world.Has<Office>(office))
                continue;

            var reserved = reservedByOffice.GetValueOrDefault(office);
            var employees = employeesByOffice.GetValueOrDefault(office);
            var seats = reserved;
            if (!world.Get<Office>(office).IsClosed)
                seats += Math.Max(0, world.Get<Office>(office).Capacity - employees - reserved);

            if (seats <= 0)
                continue;

            openings += seats;

            // No door, no walk: an office with no placement can never be "near".
            if (world.Has<Placement>(office))
                doors.Add((world.Get<Placement>(office).Entry, seats));
        }

        return new SeatMarket(postings, openings, doors.ToArray());
    }

    /// <summary>
    /// "Why have I no job?" measured from <paramref name="from"/> — the tile the life stands on.
    /// Null when there is no tile: on a map-less world a distance would be a fiction, so the answer is
    /// absent rather than invented.
    /// </summary>
    public PlayerSeatSearchStatus? Describe(TileCoord? from, int walkBudgetTiles)
    {
        if (from is not { } origin)
            return null;

        var near = 0;
        var nearest = -1;
        foreach (var (door, seats) in doors)
        {
            var distance = origin.ManhattanDistanceTo(door);
            if (nearest < 0 || distance < nearest)
                nearest = distance;
            if (distance <= walkBudgetTiles)
                near += seats;
        }

        var outcome = Openings == 0
            ? SeatSearchOutcomes.NoOpenings
            : near == 0
                ? SeatSearchOutcomes.NoneNear
                : SeatSearchOutcomes.Near;

        return new PlayerSeatSearchStatus(outcome, Postings, Openings, near, nearest, walkBudgetTiles);
    }
}
