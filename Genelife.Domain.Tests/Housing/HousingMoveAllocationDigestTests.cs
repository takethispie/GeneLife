using Arch.Core;
using Genelife.Application.Systems;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Housing;
using Genelife.Values;

namespace Genelife.UnitTests.Housing;

/// <summary>
/// Behaviour guard for the housing-move allocation index (t_980c1c7f).
///
/// The monthly housing pass makes one selection attempt per household, and each
/// attempt used to re-read ~10 components for every vacant unit it scanned
/// (<c>HousingMove</c> spent ~49 ms of its ~52 ms inside
/// <c>HousingAllocator.TrySelectBest</c> on the month-boundary tick). The pass now hoists
/// each unit's invariants - tier, capacity,
/// condition, neighbourhood score and market rent - into a per-pass index and
/// scans that instead.
///
/// The digest below is the observable outcome of the pass (per household: tenure,
/// the unit it holds by stock ordinal, rent, last move tick; plus every unit's
/// occupant count and the vacancy/move counters). It was captured from the code
/// BEFORE the index existed, so a green run here is a behaviour-preservation
/// proof, not a restatement of the new implementation.
/// </summary>
public class HousingMoveAllocationDigestTests
{
    private const string ExpectedDigest =
        "alloc[22:Renter:1:10560:0|24:Renter:2:10560:0|27:Renter:3:10560:0|31:Renter:4:10560:0|" +
        "33:Renter:5:11520:0|36:Renter:6:11520:0|40:Renter:7:11520:0|42:Renter:8:16800:0|" +
        "45:Renter:9:16800:0|49:Renter:0:40000:0] occupancy[2,1,2,3,1,2,3,1,2,3,0,0,0,0,0,0] " +
        "vacant=6 moves=9";

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void MonthlyPass_AllocatesTheSameUnitsAsTheLiveComponentScan()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);

        // Distinct tiers, conditions and neighbourhoods give the rent and the
        // move ordering real choices to make.
        HousingBootstrap.CreateProperty(world, economy, "Alpha", HousingTier.Basic, 5, 0.7f, 0.4f, 0);
        HousingBootstrap.CreateProperty(world, economy, "Bravo", HousingTier.Basic, 3, 0.9f, 0.8f, 0);
        HousingBootstrap.CreateProperty(world, economy, "Charly", HousingTier.Comfortable, 3, 0.6f, 0.5f, 0);
        HousingBootstrap.CreateProperty(world, economy, "Delta", HousingTier.Shelter, 3, 0.2f, 0.3f, 0);
        HousingBootstrap.CreateProperty(world, economy, "Echo", HousingTier.Luxury, 2, 0.95f, 0.9f, 0);

        var units = new List<Entity>();
        var unitQuery = new QueryDescription().WithAll<HousingUnit>();
        world.Query(in unitQuery, (Entity entity, ref HousingUnit _) => units.Add(entity));
        units.Sort((a, b) => a.Id.CompareTo(b.Id));
        var ordinal = new Dictionary<Entity, int>();
        for (var i = 0; i < units.Count; i++)
            ordinal[units[i]] = i;

        // Mostly homeless households - the boundary's dominant path - with varying
        // sizes so the capacity filter bites.
        var households = new List<Entity>();
        for (var i = 0; i < 9; i++)
            households.Add(AddHousehold(world, economy, members: 1 + i % 3, wallet: Money.FromUnits(200m + i * 50m)));

        // A housed household over the rent-burden ladder exercises the voluntary
        // move path (neighbourhood-desc ordering) alongside the homeless path.
        var mover = AddHousehold(world, economy, members: 2, wallet: Money.FromUnits(20_000m));
        households.Add(mover);
        var currentUnit = units[0];
        economy.Housing.MoveIn(currentUnit, mover);
        var moverData = world.Get<Household>(mover);
        moverData.Unit = currentUnit;
        moverData.MonthlyRent = Money.FromUnits(400m);
        moverData.OverburdenMonths = 5;
        world.Get<Household>(mover) = moverData;

        new HousingMoveSystem(world, economy, interval: 1).Update(5_000_000);

        var allocations = string.Join("|", households.Select(household =>
        {
            var data = world.Get<Household>(household);
            var slot = data.Unit == Entity.Null ? -1 : ordinal[data.Unit];
            return $"{household.Id}:{data.Tenure}:{slot}:{data.MonthlyRent.Cents}:{data.LastMoveTick}";
        }));
        var occupancy = string.Join(",", units.Select(unit => world.Get<HousingUnit>(unit).OccupantCount));

        var combined =
            $"alloc[{allocations}] occupancy[{occupancy}] " +
            $"vacant={economy.Housing.VacancyCount()} moves={economy.Housing.Market.MovesThisYear}";

        Assert.Equal(ExpectedDigest, combined);
    }

    private static Entity AddHousehold(World world, EconomyContext economy, int members, Money wallet)
    {
        var head = world.Create(new GenName("Head"), new Alive(30), new Wallet(wallet));
        var household = world.Create(new Household { Head = head, Unit = Entity.Null, Tenure = Tenure.Renter, MemberCount = members });
        economy.Housing.AllocateNetworkId(head);
        economy.Housing.AllocateNetworkId(household);

        world.Add(head, new HouseholdMember(household, HouseholdRole.Head));
        economy.Housing.AddMember(head, household);

        for (var i = 1; i < members; i++)
        {
            var member = world.Create(new GenName($"Member{i}"), new Alive(25), new Wallet(Money.Zero));
            economy.Housing.AllocateNetworkId(member);
            world.Add(member, new HouseholdMember(household, HouseholdRole.Other));
            economy.Housing.AddMember(member, household);
        }

        return household;
    }
}
