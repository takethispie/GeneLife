using Arch.Core;
using Genelife.Application.Systems;
using Genelife.Components.Employment;
using Genelife.Components.Gen;
using Genelife.Economy;
using Genelife.Messages.Events;
using Genelife.Values;

namespace Genelife.UnitTests.Economy;

/// <summary>
/// GLF-66, the two source fixes <c>docs/payslip.md</c> §1/§4 require to land WITH the read, or the
/// document is wrong in exactly the cycle it explains:
/// <list type="number">
/// <item><c>WagesPaid.PensionCents</c> folded the employee's withheld pension together with the
/// employer's contribution — a payslip built from it would print a company cost as a deduction.</item>
/// <item>the part-paid remainder lived only on the separate <c>WagesDeferred</c> event, so a payslip
/// could report what was paid and silently omit what the cycle owed.</item>
/// </list>
/// These tests read the event <see cref="PayrollSystem.PayShift"/> emits and assert both, plus the
/// arithmetic the document promises: gross = net + income tax + employee pension + unpaid remainder.
/// </summary>
public sealed class PayslipSourceTests
{
    private const long Tick = 2 * 9_600; // day 2 at the default clock

    private static (World World, EconomyContext Economy, Entity Company, Entity Employee, PayrollSystem Payroll) Fixture(
        decimal companyCapitalUnits, decimal incomeTaxRate = 0.20m)
    {
        var world = World.Create();
        var economy = new EconomyContext(world, options: new EconomyOptions
        {
            // Chosen to divide 100 cents exactly: tax 20, employee pension 5, employer pension 7.
            IncomeTaxRate = incomeTaxRate,
            EmployeePensionRate = 0.05m,
            EmployerPensionRate = 0.07m,
        });

        var company = world.Create();
        world.Add(company, new NetworkId(9001));
        economy.Accounts.GetOrCreate(company, Money.FromUnits(companyCapitalUnits), 0);

        var employee = world.Create();
        world.Add(employee, new NetworkId(7));
        world.Add(employee, new Employee(company, Entity.Null, "Associate", Money.FromUnits(90m)));

        // 90 units per 90-day cycle is exactly 100 cents for the day's wage.
        return (world, economy, company, employee, new PayrollSystem(world, economy));
    }

    private static WagesPaid Emitted(World world, EconomyContext economy, PayrollSystem payroll, Entity employee)
    {
        payroll.PayShift(employee, Tick);
        return economy.PendingEvents.OfType<WagesPaid>().Single();
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_employee_pension_and_the_employer_contribution_are_separate_on_the_event()
    {
        var (world, economy, _, employee, payroll) = Fixture(companyCapitalUnits: 10_000m);

        var paid = Emitted(world, economy, payroll, employee);

        Assert.Equal(100, paid.GrossCents);
        Assert.Equal(5, paid.EmployeePensionCents); // withheld from the employee
        Assert.Equal(7, paid.EmployerPensionCents); // a company cost on top of gross
        Assert.Equal(20, paid.TaxCents);
        Assert.Equal(75, paid.NetCents);

        // The defect this replaces: one folded value of 12 (5 + 7) made the employer's cost read as
        // money the employee lost. 12 is still on the wire — as the SUM of two named fields, not as a
        // deduction the payslip would print.
        Assert.Equal(12, paid.EmployeePensionCents + paid.EmployerPensionCents);
        Assert.Equal(0, paid.UnpaidGrossCents);
        Assert.Equal(0, paid.UnpaidNetCents);

        // The document's promise, in one line: what the cycle owed is the sum of what was paid to the
        // employee side plus what it could not fund.
        Assert.Equal(paid.GrossCents, paid.NetCents + paid.TaxCents + paid.EmployeePensionCents + paid.UnpaidGrossCents);

        world.Dispose();
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_shortfall_rides_the_same_event_as_the_part_paid_remainder()
    {
        // Cash needed is net 75 + tax 20 + employee pension 5 + employer pension 7 = 107 cents;
        // the company has 50, so every line is scaled down and the rest is the remainder.
        var (world, economy, _, employee, payroll) = Fixture(companyCapitalUnits: 0.50m);

        var paid = Emitted(world, economy, payroll, employee);

        // scale = 50 / 107; every line is floored by ScaleDown, so these ARE the cycle's numbers.
        Assert.Equal(100, paid.GrossCents);
        Assert.Equal(35, paid.NetCents);
        Assert.Equal(9, paid.TaxCents);
        Assert.Equal(2, paid.EmployeePensionCents);
        Assert.Equal(3, paid.EmployerPensionCents);
        Assert.Equal(54, paid.UnpaidGrossCents);
        Assert.Equal(40, paid.UnpaidNetCents);

        Assert.True(paid.UnpaidGrossCents > 0, "a company that cannot fund the cycle must state a remainder");
        Assert.True(paid.UnpaidNetCents > 0, "the unpaid net is part of the remainder too");
        Assert.Equal(paid.GrossCents, paid.NetCents + paid.TaxCents + paid.EmployeePensionCents + paid.UnpaidGrossCents);

        world.Dispose();
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_withholding_rate_above_100_percent_states_no_remainder_rather_than_a_negative_one()
    {
        // EconomyOptions does not validate the withholding rates, so a tax rate above 100% is a
        // configuration a payslip can be asked to print. Net is clamped to zero at plan time and the
        // employee side then withholds 155 cents against a 100-cent gross; the remainder is 0, not -55.
        var (world, economy, _, employee, payroll) = Fixture(companyCapitalUnits: 10_000m, incomeTaxRate: 1.50m);

        var paid = Emitted(world, economy, payroll, employee);

        Assert.Equal(100, paid.GrossCents);
        Assert.Equal(0, paid.NetCents);
        Assert.Equal(150, paid.TaxCents);
        Assert.Equal(5, paid.EmployeePensionCents);

        // The clamp: a payslip may never show a negative "what the cycle still owed".
        Assert.Equal(0, paid.UnpaidGrossCents);
        Assert.Equal(0, paid.UnpaidNetCents);

        world.Dispose();
    }
}
