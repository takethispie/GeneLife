using Arch.Core;
using Genelife.Application.Systems;
using Genelife.Components.Company;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Economy;
using Genelife.Values;

namespace Genelife.UnitTests.Economy;

/// <summary>
/// Behaviour guard for the supplier-draw optimisation in
/// <see cref="ConsumerSpendingSystem"/>.
///
/// The monthly pass used to pick a supplier by walking the whole supplier list
/// twice per purchase (sum the weights, then scan for the first cumulative weight
/// above the roll). With one company per firm that is O(households x categories x
/// suppliers) and it was the single largest cost in the month-boundary tick. The
/// pass now freezes the weights into a prefix-sum array once and binary-searches
/// it, which must select exactly the same supplier for the same roll and consume
/// exactly the same RNG stream.
///
/// The digest below is the observable outcome of that draw sequence (per-company
/// revenue plus every wallet balance). It was captured from the code BEFORE the
/// index existed, so a green run here is a behaviour-preservation proof, not a
/// restatement of the new implementation.
/// </summary>
public class ConsumerSpendingSupplierDrawTests
{
    private const string ExpectedDigest =
        "revenue[0:165600|1:37950|2:95450|3:10350|4:205850|5:36800] wallets[77000|77000|77000|77000|77000|77000|77000|77000|77000|77000|77000|77000|77000|77000|77000|77000|77000|77000|77000|77000|77000|77000|77000|77000]";

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void MonthlyPass_DrawsTheSameSuppliersAsTheLinearScan()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);

        // Distinct office capacities give the firms distinct draw weights
        // (1 + employees * 7 + capacity * 3), so the draw is a real choice.
        var capacities = new[] { 10, 3, 7, 1, 20, 5 };
        var companies = new List<Entity>();
        for (var i = 0; i < capacities.Length; i++)
        {
            var company = world.Create(
                new CompanyName($"Firm{i}"),
                CompanyAccount.Create(Money.Zero, 0));
            world.Create(new Office($"HQ{i}", company, capacities[i]));
            companies.Add(company);
        }

        var genoses = new List<Entity>();
        for (var i = 0; i < 24; i++)
        {
            var wallet = Money.FromUnits(1_000m);
            genoses.Add(world.Create(new GenName($"G{i}"), new Wallet(wallet)));
        }

        new ConsumerSpendingSystem(world, economy, interval: 1).Update(100);

        var digest = string.Join(
            "|",
            companies.Select((company, index) =>
            {
                var cents = economy.PendingRevenue.TryGetValue(company, out var pending)
                    ? pending.Total.Cents
                    : 0;
                return $"{index}:{cents}";
            }));

        var wallets = string.Join(
            "|",
            genoses.Select(genos => world.Get<Wallet>(genos).Balance.Cents.ToString()));

        var combined = $"revenue[{digest}] wallets[{wallets}]";

        Assert.Equal(ExpectedDigest, combined);
    }
}
