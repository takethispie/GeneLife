using Arch.Core;
using Arch.Core.Extensions;
using Genelife.Api.Repositories;
using Genelife.Application.Systems;
using Genelife.Components.Company;
using Genelife.Components.Employment;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Player;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Housing;
using Genelife.Messages.Events;
using Genelife.Player;
using Genelife.Values;

namespace Genelife.Api.Services;

/// <summary>
/// A newly enrolled player's FIRST life is minted with the state it needs to survive its first day:
/// a spendable wallet, a home with a stocked pantry, and a seat.
///
/// <para><b>Why this is not a client action.</b> A client action needs a target it has to discover
/// (a unit id, a posting id) and a proximity check it has to satisfy, so "can I survive my first
/// day" would depend on the dial and on walking to a door — neither of which exists at enrolment
/// (GLF-58). More importantly it could run twice: a re-submitted action is an ordinary command,
/// while this runs exactly where the LIFE is minted.</para>
///
/// <para><b>Why it cannot double-grant.</b> Two independent guards, and either alone is enough:
/// the caller runs it only when the player PROFILE is new (a reconnect, an heir and a restore all
/// find an existing profile), and <see cref="AlreadyOnboarded"/> refuses a life that already has a
/// wallet, a household or a job. A wallet that re-funded on every login would be a money printer;
/// the tests call this twice and re-enrol the same player, and the balance does not move.</para>
///
/// <para><b>What it mirrors.</b> The world already mints an adult arriving mid-world with exactly
/// these three things: <c>PopulationInflowSystem.TryCreateArrival</c> creates the household, places
/// it with <see cref="HousingAllocator.TryAssignBest"/> and records the starting cash as a
/// <see cref="LedgerKind.Grant"/> with a reference (and <c>PopulationGenerator</c> seeds every
/// generated adult's wallet the same way). This is that same act for a player, with the same kind,
/// the same audit trail and the same "once per life" shape — not a new money source.</para>
///
/// <para><b>What it deliberately does not do:</b> no deposit is charged (the lease action does not
/// charge one either), no shift is invented (a player works by attending their own office,
/// <c>PlayerEmploymentSystem</c>), and nothing here touches rent or pay cadence.</para>
/// </summary>
public sealed class PlayerOnboarding
{
    /// <summary>
    /// The settle-in grant, in the world's currency. Equal to the low end of what the generator
    /// gives a working adult (<c>PopulationGenerator</c>: 400-600), and about three to five months
    /// of the cheapest vacant unit's rent, so the first pay cycle can arrive before arrears do.
    /// </summary>
    public static readonly Money StartingGrant = Money.FromUnits(400m);

    /// <summary>Meals in the larder at move-in: six food units (a grocery meal spends 1-3).</summary>
    public const int StarterFoodUnits = 6;

    /// <summary>How many open postings enrolment will try before giving up on the job half.</summary>
    private const int MaxPostingAttempts = 20;

    private readonly World world;
    private readonly EconomyContext economy;
    private readonly HouseholdRepository households;
    private readonly HousingAllocator allocator;

    public PlayerOnboarding(World world, EconomyContext economy, NetworkIdRegistry networkIds)
    {
        this.world = world;
        this.economy = economy;
        households = new HouseholdRepository(world, networkIds, economy);
        allocator = new HousingAllocator(world, economy);
    }

    /// <summary>
    /// Give one freshly minted player life its starting state. Returns what was actually granted, or
    /// null when the life was already onboarded (the money-printer guard) or the world is not usable.
    ///
    /// <para>Each half is best-effort and independent: a world with no vacant unit still funds and
    /// hires, a world with no open seat still funds and houses. The result says which, and
    /// <see cref="PlayerOnboarded"/> carries the same facts.</para>
    /// </summary>
    public PlayerOnboarded? TryOnboard(string playerId, Entity genos, long tick)
    {
        if (string.IsNullOrWhiteSpace(playerId) || !world.IsAlive(genos) || world.Has<Dead>(genos))
            return null;
        if (AlreadyOnboarded(genos))
            return null;

        var networkId = NetworkIdOf(genos);

        // 1. The money. Ledgered as a GRANT (the world's own kind for a starting balance), before the
        //    home so the unit can be chosen against a real income figure.
        LifeSystemHelpers.EnsureWallet(world, genos);
        ref var wallet = ref world.Get<Wallet>(genos);
        wallet.Balance += StartingGrant;
        economy.Ledger.Record(
            Guid.NewGuid(),
            tick,
            LedgerKind.Grant,
            null,
            networkId,
            StartingGrant,
            "player.onboarding.grant",
            "enrolment");

        // A minor cannot head a household or hold a seat (HouseholdRepository refuses a child head), so
        // a player-controlled child gets the wallet only; a guardian covers the rest. Every minted
        // player life is an adult — this guards the admin SetOwner-of-a-child edge.
        var adult = !world.Has<Alive>(genos) || world.Get<Alive>(genos).Age >= economy.Life.Policy.WorkStartAge;

        // 2. The home. Cheapest vacant unit the grant can carry; shelter only when nothing else is free.
        var household = Entity.Null;
        var unit = Entity.Null;
        var foodUnits = 0;
        if (adult && allocator.RankVacant(StartingGrant, members: 1, includeShelter: true).Count > 0)
        {
            var householdId = households.Create(networkId, tick);
            if (households.TryGet(householdId, out household))
            {
                if (allocator.TryAssignBest(household, tick, incomeOverride: StartingGrant))
                {
                    unit = economy.Housing.UnitOf(household);
                    if (unit != Entity.Null)
                    {
                        var lease = new PlayerHousing(household, unit, tick, Money.Zero);
                        if (world.Has<PlayerHousing>(genos))
                            world.Get<PlayerHousing>(genos) = lease;
                        else
                            world.Add(genos, lease);

                        var pantry = new HouseholdPantry
                        {
                            FoodUnits = StarterFoodUnits,
                            LastPurchaseTick = tick
                        };
                        if (world.Has<HouseholdPantry>(household))
                            world.Get<HouseholdPantry>(household) = pantry;
                        else
                            world.Add(household, pantry);
                        foodUnits = StarterFoodUnits;
                    }
                }
            }
        }

        // 3. The seat. A posting is only a vacancy once it has an open SEAT entity, and the hire goes
        //    through the same HiringSystem call a player accepting an offer uses (fee, solvency, index).
        var office = Entity.Null;
        var company = Entity.Null;
        var salary = Money.Zero;
        var hiring = new HiringSystem(world, economy.Employment, economy: economy);

        // First, a seat that already exists (a world where someone has left re-posts one).
        if (adult)
        {
            foreach (var postingEntity in PostingsWithOpenSeat())
            {
                if (TryHirePosting(postingEntity))
                    break;
            }
        }

        // Then, a seat the office can still hold. A freshly generated world has NO open seat by
        // construction: the generator sizes seats at workers x (1 - unemployment) and DirectHire fills
        // every one, so every posting closes while the office keeps spare capacity. The PO's shape is
        // "signing in grants a job", so enrolment reserves one seat — the same OpenPosition/OpenSeats
        // accounting RepostSeat uses when an employee leaves — and the company still pays the real
        // recruitment fee through TryHire. Office capacity is the bound: a full office gets no seat.
        if (adult && office == Entity.Null)
        {
            foreach (var postingEntity in PostingsWithOfficeCapacity())
            {
                var posting = world.Get<JobPosting>(postingEntity);
                var seat = ReserveSeat(postingEntity, in posting);
                if (seat == Entity.Null)
                    continue;

                if (TryHirePosting(postingEntity))
                    break;

                ReleaseSeat(seat, postingEntity);
            }
        }

        if (office != Entity.Null)
        {
            var employment = new PlayerEmployment(office, tick, PlayerEmploymentSource.Onboarding);
            if (world.Has<PlayerEmployment>(genos))
                world.Get<PlayerEmployment>(genos) = employment;
            else
                world.Add(genos, employment);
        }

        bool TryHirePosting(Entity postingEntity)
        {
            if (!hiring.TryHireApplicant(genos, postingEntity, tick, out _))
                return false;

            var posting = world.Get<JobPosting>(postingEntity);
            office = posting.Office;
            company = posting.Company;
            salary = posting.SalaryPerCycle;
            return true;
        }

        var result = new PlayerOnboarded(
            playerId,
            networkId,
            StartingGrant.Cents,
            NetworkIdOf(household),
            NetworkIdOf(unit),
            foodUnits,
            NetworkIdOf(office),
            NetworkIdOf(company),
            salary.Cents,
            tick);
        economy.Emit(result);
        return result;
    }

    /// <summary>
    /// The money-printer guard: a life that already owns anything is not a new enrolment. Checks the
    /// three things this method gives, so a second run (or any earlier life) is a no-op.
    /// </summary>
    private bool AlreadyOnboarded(Entity genos) =>
        world.Has<Wallet>(genos) ||
        world.Has<HouseholdMember>(genos) ||
        world.Has<Employee>(genos);

    /// <summary>
    /// Postings that are open AND have a seat entity, in a deterministic order (by network id), so a
    /// retry in the same world makes the same choice and a test can name it. A posting with
    /// <c>OpenSeats &gt; 0</c> but no seat entity is NOT a vacancy and is skipped.
    /// </summary>
    private IEnumerable<Entity> PostingsWithOpenSeat()
    {
        var byPosting = new HashSet<Entity>();
        world.Query(in new QueryDescription().WithAll<OpenPosition>(),
            (Entity entity, ref OpenPosition seat) => byPosting.Add(seat.Posting));

        return Candidates((entity, posting) =>
            !posting.IsClosed && posting.OpenSeats > 0 && byPosting.Contains(entity));
    }

    /// <summary>
    /// Postings whose OFFICE still has unused capacity — the only postings a first-day seat may be
    /// reserved on. Capacity, not a seat count, is what makes that reservation honest.
    /// </summary>
    private IEnumerable<Entity> PostingsWithOfficeCapacity() =>
        Candidates((entity, posting) =>
            posting.Office != Entity.Null &&
            world.IsAlive(posting.Office) &&
            !world.Get<Office>(posting.Office).IsClosed &&
            OfficeSeatAccounting.AvailableSeats(world, posting.Office) > 0);

    private IEnumerable<Entity> Candidates(Func<Entity, JobPosting, bool> predicate)
    {
        var candidates = new List<(ulong NetworkId, Entity Posting)>();
        world.Query(in new QueryDescription().WithAll<JobPosting>(),
            (Entity entity, ref JobPosting posting) =>
            {
                if (!predicate(entity, posting))
                    return;
                candidates.Add((NetworkIdOf(entity), entity));
            });

        candidates.Sort((a, b) => a.NetworkId.CompareTo(b.NetworkId));
        return candidates.Take(MaxPostingAttempts).Select(candidate => candidate.Posting).ToList();
    }

    /// <summary>
    /// Reserve one seat on an existing posting, using the same accounting a re-posted seat uses
    /// (<see cref="LifeSystemHelpers"/>'s RepostSeat): a real <see cref="OpenPosition"/> entity, one more
    /// open seat, one more total seat, and the posting re-opened. Returns the seat entity, or
    /// <see cref="Entity.Null"/> when the posting vanished.
    /// </summary>
    private Entity ReserveSeat(Entity postingEntity, in JobPosting posting)
    {
        if (!world.IsAlive(postingEntity) || !world.Has<JobPosting>(postingEntity))
            return Entity.Null;

        var seat = world.Create(new OpenPosition(postingEntity));
        var reserved = posting;
        reserved.OpenSeats++;
        reserved.TotalSeats++;
        reserved.IsClosed = false;
        world.Get<JobPosting>(postingEntity) = reserved;
        OfficeSeatAccounting.RefreshUsedSeats(world, posting.Office);
        return seat;
    }

    /// <summary>Undo a reservation whose hire failed, so a refused company leaves no phantom seat.</summary>
    private void ReleaseSeat(Entity seat, Entity postingEntity)
    {
        if (world.IsAlive(seat))
            world.Destroy(seat);

        if (!world.IsAlive(postingEntity) || !world.Has<JobPosting>(postingEntity))
            return;

        var posting = world.Get<JobPosting>(postingEntity);
        posting.OpenSeats = Math.Max(0, posting.OpenSeats - 1);
        posting.TotalSeats = Math.Max(0, posting.TotalSeats - 1);
        posting.IsClosed = posting.OpenSeats == 0;
        world.Get<JobPosting>(postingEntity) = posting;
        if (world.IsAlive(posting.Office))
            OfficeSeatAccounting.RefreshUsedSeats(world, posting.Office);
    }

    private ulong NetworkIdOf(Entity entity) =>
        world.IsAlive(entity) && world.Has<NetworkId>(entity)
            ? world.Get<NetworkId>(entity).Value
            : 0UL;
}