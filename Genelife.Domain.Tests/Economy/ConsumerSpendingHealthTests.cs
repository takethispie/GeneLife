using Arch.Core;
using Genelife.Application.Systems;
using Genelife.Components.Company;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Values;

namespace Genelife.UnitTests.Economy;

/// <summary>
/// Health recovery must be reachable for an ordinary renter, not only below
/// Shelter-tier rent. Before the fix the discretionary pool was the monthly budget
/// minus protected essentials minus rent, and the waterfall then took Leisure to its
/// full share before Health saw anything. For every tier above Shelter the pool was
/// negative (Basic rent ~$120 against $230 - $138 = $92 of budget), so
/// <c>ConsumptionState.HealthPurchased</c> — the flag that drives <c>HealthSystem</c>'s
/// only purchase-based <c>+1.5</c> care term — could never be set, regardless of income
/// or wealth. See docs/research/population-continuity-decision.md §3.
/// </summary>
public class ConsumerSpendingHealthTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void BasicTierRenter_OnAFullWallet_BuysHealthCare()
    {
        // A Basic-tier renter at a market rent near the tier's $120 base, holding more
        // than one month's cash. Rent is a prior claim on the wallet, not on the
        // consumption budget, so the household still has a discretionary pool and
        // Health must get its declared share of it.
        var (world, economy, genos) = Renter(
            HousingTier.Basic,
            rent: Money.FromUnits(120m),
            wallet: Money.FromUnits(1_000m));

        new ConsumerSpendingSystem(world, economy, interval: 1).Update(100);

        Assert.True(
            world.Get<ConsumptionState>(genos).HealthPurchased,
            "a Basic-tier renter with a discretionary pool must be able to buy care");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void ComfortableTierRenter_OnAFullWallet_BuysHealthCare()
    {
        // The defect was "a Comfortable renter with a full wallet can never buy care";
        // it must now be reachable at every tier above Shelter.
        var (world, economy, genos) = Renter(
            HousingTier.Comfortable,
            rent: Money.FromUnits(200m),
            wallet: Money.FromUnits(1_000m));

        new ConsumerSpendingSystem(world, economy, interval: 1).Update(100);

        Assert.True(world.Get<ConsumptionState>(genos).HealthPurchased);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void TinyPool_IsSplitAcrossEveryDiscretionaryShare()
    {
        // Rent $120 leaves a $32 pool once essentials and rent are set aside — far
        // below the $92 the three declared shares sum to. It must be distributed
        // proportionally rather than letting Leisure take it all, so all three
        // categories are funded.
        var (world, economy, genos) = Renter(
            HousingTier.Basic,
            rent: Money.FromUnits(120m),
            wallet: Money.FromUnits(290m));

        new ConsumerSpendingSystem(world, economy, interval: 1).Update(100);

        var state = world.Get<ConsumptionState>(genos);
        Assert.True(state.HealthPurchased, "Health must be funded from a tiny pool");
        Assert.True(state.LeisurePurchased, "Leisure must still be funded");
        Assert.True(state.DurablePurchased, "Durable must still be funded");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void OwnerWithNoRent_StillGetsEachDeclaredShare()
    {
        // No rent: the pool ($92) covers every declared share, so the pre-existing
        // full-share allocation is unchanged (Leisure 20%, Health 10%, Durable 10%).
        var (world, economy, genos) = Renter(
            HousingTier.Basic,
            rent: Money.Zero,
            wallet: Money.FromUnits(1_000m),
            tenure: Tenure.Owner);

        new ConsumerSpendingSystem(world, economy, interval: 1).Update(100);

        var state = world.Get<ConsumptionState>(genos);
        Assert.True(state.LeisurePurchased);
        Assert.True(state.HealthPurchased);
        Assert.True(state.DurablePurchased);
    }

    private static (World World, EconomyContext Economy, Entity Genos) Renter(
        HousingTier tier,
        Money rent,
        Money wallet,
        Tenure tenure = Tenure.Renter)
    {
        var world = World.Create();
        var economy = new EconomyContext(world);

        var company = world.Create(new CompanyName("Clinic"), CompanyAccount.Create(Money.Zero, 0));
        world.Create(new Office("HQ", company, 10));

        var genos = world.Create(
            new GenName("Renter"),
            new Alive(35),
            new Wallet(wallet));

        var household = world.Create(new Household
        {
            Head = genos,
            Tenure = tenure,
            MonthlyRent = rent,
            MemberCount = 1
        });
        world.Add(genos, new HouseholdMember(household, HouseholdRole.Head));
        economy.Housing.AddMember(genos, household);

        return (world, economy, genos);
    }
}
