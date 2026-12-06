using System.Text;
using Arch.Core;
using Genelife.Api.Services;
using Genelife.Components.Employment;
using Genelife.Components.Housing;
using Genelife.Map;
using Genelife.Values;

namespace Genelife.UnitTests.Admin;

/// <summary>
/// GLF-67's payroll measurement, taken <b>before</b> writing the per-shift change (god's instruction: a company
/// that pays at every shift end has a different solvency path than one paying per cycle, so measure it).
///
/// <para>It answers three numbers on the product world: what the town's wage bill is per pay cycle, what cash
/// the companies actually hold, and how many <i>days</i> of wages that cash covers — the figure that decides
/// whether daily/per-shift posting is a cash-flow change or a solvency event. It also states the rent side for
/// the same world, so the two postings the session target depends on are measured together.</para>
///
/// <para><c>Scenario</c> category: it builds 16,000² / 2,500 lives, so the fast loop skips it.</para>
/// </summary>
public sealed class PayrollSolvencyProbeTests
{
    [Fact(Timeout = TestTimeouts.Scenario)]
    [Trait("Category", "Scenario")]
    public void The_town_s_wage_bill_against_its_cash_decides_the_posting_period()
    {
        var engine = new SimulationEngine { MapOptions = MapOptions.Default, AllowProductExtent = true };
        engine.Initialize();
        engine.GeneratePopulation(2500);

        var clock = engine.Economy!.Clock;
        var daysPerPayCycle = Math.Max(1, clock.TicksPerPayCycle / clock.TicksPerDay);

        var (employees, payrollCents, cashCents, rentCents) = engine.ExecuteWithWorld(world =>
        {
            var count = 0;
            var payroll = 0L;
            world.Query(in new QueryDescription().WithAll<Employee>(), (ref Employee employee) =>
            {
                count++;
                payroll += employee.SalaryPerCycle.Cents;
            });

            var cash = 0L;
            world.Query(in new QueryDescription().WithAll<Genelife.Components.Company.CompanyAccount>(),
                (ref Genelife.Components.Company.CompanyAccount account) => cash += account.Balance.Cents);

            var rent = 0L;
            world.Query(in new QueryDescription().WithAll<Household>(), (ref Household household) =>
            {
                rent += household.MonthlyRent.Cents;
            });
            return (count, payroll, cash, rent);
        });

        var perDayWageCents = payrollCents / daysPerPayCycle;
        var coverageDays = perDayWageCents <= 0 ? -1 : cashCents / perDayWageCents;

        var report = new StringBuilder()
            .AppendLine("GLF-67 payroll solvency probe — default world (16,000², 2,500 genoses)")
            .AppendLine($"clock            : TicksPerDay={clock.TicksPerDay} TicksPerPayCycle={clock.TicksPerPayCycle} " +
                        $"DaysPerMonth={clock.DaysPerMonth}")
            .AppendLine($"employees        : {employees}")
            .AppendLine($"wage bill/cycle  : {Money.FromCents(payrollCents)}   ({daysPerPayCycle} in-game days per pay cycle)")
            .AppendLine($"wage bill/day    : {Money.FromCents(perDayWageCents)}")
            .AppendLine($"company cash     : {Money.FromCents(cashCents)}")
            .AppendLine($"wage coverage    : {(coverageDays < 0 ? "n/a" : $"{coverageDays} days of wages on hand")}")
            .AppendLine($"rent/day (town)  : {Money.FromCents(rentCents / Math.Max(1, clock.DaysPerMonth))}")
            .AppendLine($"rent/month (town): {Money.FromCents(rentCents)}")
            .ToString();

        File.WriteAllText("/tmp/glf67-payroll.txt", report);

        Assert.True(employees > 0);
        Assert.True(payrollCents > 0);

        engine.Shutdown();
    }
}
