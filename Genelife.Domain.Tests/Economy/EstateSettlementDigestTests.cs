using Arch.Core;
using Genelife.Application.Systems;
using Genelife.Components.Family;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Family;
using Genelife.Life;
using Genelife.Messages.Events;
using Genelife.Values;

namespace Genelife.UnitTests.Economy;

/// <summary>
/// Behaviour guard for the EstateSettlement month-boundary optimisation.
///
/// Before the change, <c>EstateSettlementSystem.Update</c> drained the month's
/// estate queue and each settlement called
/// <c>RelationshipService.RemoveEdgesForGenos</c>, which walked every
/// Relationship entity in the world. With 1,121 deaths and 5,234 edges that was
/// 5.9M edge visits inside one tick (52.3 of the 55.2 ms the pass cost).
/// The edge lookup now reads the relationship index's per-genos edge list, so
/// the per-estate cost no longer scales with the world's edge count.
///
/// The digest below is the observable outcome of the whole pass - ledger rows,
/// heir wallets, savings, government balance, housing ownership and the emitted
/// events - captured from the code BEFORE the change. A green run here is the
/// behaviour-preservation proof: same heirs, same amounts, same
/// funeral/arrears/escheat split, same ledger rows.
/// </summary>
public class EstateSettlementDigestTests
{
    // Captured from origin/develop (pre-change) in a throwaway worktree.
    private const string ExpectedDigest =
        "ledger[CapitalInjected:>18446744073709551603:10000000:bank.capital;" +
        "Inheritance:1>2:32500:estate.inheritance;Inheritance:1>3:16250:estate.inheritance;" +
        "Inheritance:1>4:16250:estate.inheritance;Inheritance:8>18446744073709551605:10000:estate.escheat;" +
        "FuneralCost:1>18446744073709551605:10000:estate.funeral;" +
        "FuneralCost:8>18446744073709551605:10000:estate.funeral] " +
        "wallets[deceased=0;partner=32500;adult=16250;minor=16250;landlord=50000;loner=0] " +
        "gov=30000 unitOwner=partner " +
        "events[InheritancePaid { GenosNetworkId = 1, HeirNetworkId = 2, AmountCents = 32500, Tick = 10 };" +
        "InheritancePaid { GenosNetworkId = 1, HeirNetworkId = 3, AmountCents = 16250, Tick = 10 };" +
        "InheritancePaid { GenosNetworkId = 1, HeirNetworkId = 4, AmountCents = 16250, Tick = 10 };" +
        "EstateSettled { GenosNetworkId = 1, AssetsCents = 125000, DebtsCents = 50000, FuneralCents = 10000, " +
        "TaxCents = 0, DistributedCents = 65000, EscheatCents = 0, Heirs = 3, Tick = 10 };" +
        "EscheatRecorded { GenosNetworkId = 8, AmountCents = 10000, Tick = 10 };" +
        "EstateSettled { GenosNetworkId = 8, AssetsCents = 20000, DebtsCents = 0, FuneralCents = 10000, " +
        "TaxCents = 0, DistributedCents = 0, EscheatCents = 10000, Heirs = 0, Tick = 10 }]";

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void MonthOfDeaths_DrainsTheSameLedgerWalletsAndEvents()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var index = new RelationshipIndex();
        var service = new RelationshipService(world, index);

        // ── estate A: partner + two children, arrears, an owned unit ──────────
        var deceased = world.Create(
            new GenName("Deceased"),
            new Alive(60),
            new Wallet(Money.FromUnits(1_000m)),
            new SavingsAccount(Money.FromUnits(250m)),
            new NetworkId(1));
        var partner = world.Create(new GenName("Partner"), new Alive(58), new Wallet(Money.Zero), new NetworkId(2));
        var adultChild = world.Create(new GenName("Adult"), new Alive(35), new Wallet(Money.Zero), new NetworkId(3));
        var minorChild = world.Create(new GenName("Minor"), new Alive(10), new Wallet(Money.Zero), new NetworkId(4));

        var landlordHead = world.Create(new GenName("Landlord"), new Alive(45), new Wallet(Money.Zero), new NetworkId(5));
        var landlordHousehold = world.Create(new Household
        {
            Head = landlordHead,
            Unit = Entity.Null,
            Tenure = Tenure.Owner,
            MemberCount = 1
        });
        world.Add(landlordHousehold, new NetworkId(6));

        var unit = world.Create(new HousingUnit(
            Entity.Null, "A-1", HousingTier.Basic, 4, Money.FromUnits(100m), owner: landlordHousehold));

        var household = world.Create(new Household
        {
            Head = deceased,
            Unit = unit,
            Tenure = Tenure.Owner,
            MemberCount = 4,
            RentArrears = Money.FromUnits(300m),
            UtilityArrears = Money.FromUnits(200m)
        });
        world.Add(household, new NetworkId(7));

        service.CreatePair(deceased, partner, RelationshipKind.Partner, RelationshipSource.Seed, 1);
        service.CreatePair(deceased, adultChild, RelationshipKind.Parent, RelationshipSource.Seed, 1);
        service.CreatePair(deceased, minorChild, RelationshipKind.Parent, RelationshipSource.Seed, 1);

        economy.Life.EstateQueue.Add(new EstateRequest
        {
            Genos = deceased,
            Household = household,
            OwnedUnit = unit,
            Unit = unit,
            GenosNetworkId = 1,
            Name = "Deceased",
            Age = 60,
            Tick = 10,
            Heirs = [partner, adultChild, minorChild],
            HouseholdRentArrears = 300m,
            HouseholdUtilityArrears = 200m
        });

        // ── estate B: no relatives, everything escheats ───────────────────────
        var loner = world.Create(
            new GenName("Loner"),
            new Alive(80),
            new Wallet(Money.FromUnits(200m)),
            new NetworkId(8));
        economy.Life.EstateQueue.Add(new EstateRequest
        {
            Genos = loner,
            GenosNetworkId = 8,
            Name = "Loner",
            Age = 80,
            Tick = 10,
            Heirs = []
        });

        new EstateSettlementSystem(
            world,
            economy,
            relationshipIndex: index,
            relationshipService: service).Update(10);

        // Both genoses' edges are gone and the queue is drained.
        Assert.Equal(0, CountEdgesTouching(world, deceased));
        Assert.Equal(0, CountEdgesTouching(world, loner));
        Assert.Empty(economy.Life.EstateQueue);

        var ledger = string.Join(";", economy.Ledger.Recent(50)
            .OrderBy(entry => entry.Tick)
            .ThenBy(entry => entry.Kind)
            .ThenBy(entry => entry.FromNetworkId)
            .ThenBy(entry => entry.ToNetworkId)
            .ThenBy(entry => entry.Amount.Cents)
            .Select(entry =>
                $"{entry.Kind}:{entry.FromNetworkId}>{entry.ToNetworkId}:{entry.Amount.Cents}:{entry.Reference}"));

        var wallets = string.Join(";", new[]
        {
            $"deceased={WalletOf(world, deceased).Cents}",
            $"partner={WalletOf(world, partner).Cents}",
            $"adult={WalletOf(world, adultChild).Cents}",
            $"minor={WalletOf(world, minorChild).Cents}",
            $"landlord={WalletOf(world, landlordHead).Cents}",
            $"loner={WalletOf(world, loner).Cents}"
        });

        var events = string.Join(";", economy.PendingEvents
            .OfType<object>()
            .Where(e => e is EstateSettled or InheritancePaid or EscheatRecorded)
            .Select(e => e.ToString()));

        var unitOwner = world.Get<HousingUnit>(unit).Owner == partner ? "partner" : "other";

        var digest =
            $"ledger[{ledger}] " +
            $"wallets[{wallets}] " +
            $"gov={economy.Government.Balance.Cents} " +
            $"unitOwner={unitOwner} " +
            $"events[{events}]";

        Assert.Equal(ExpectedDigest, digest);
    }

    private static Money WalletOf(World world, Entity genos) =>
        world.Has<Wallet>(genos) ? world.Get<Wallet>(genos).Balance : Money.Zero;

    private static int CountEdgesTouching(World world, Entity genos)
    {
        var count = 0;
        var query = new QueryDescription().WithAll<Relationship>();
        world.Query(in query, (ref Relationship edge) =>
        {
            if (edge.From == genos || edge.To == genos)
                count++;
        });
        return count;
    }
}
