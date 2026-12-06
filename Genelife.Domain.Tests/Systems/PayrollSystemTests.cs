using Arch.Core;
using Genelife.Application.Systems;
using Genelife.Components.Company;
using Genelife.Components.Employment;
using Genelife.Components.Gen;
using Genelife.Economy;
using Genelife.Values;

namespace Genelife.UnitTests.Systems;

/// <summary>
/// GLF-67 split the payroll into two meanings, and these tests name both:
///
/// <list type="bullet">
/// <item><b>the SHIFT path pays</b> — <c>PayShift</c> credits one attended shift's share of a day's wage
/// with the same withholding as any wage;</item>
/// <item><b>the PERIODIC run settles arrears</b> — it does not pay a wage, because paying both would pay the
/// town twice. That is the invariant most likely to be broken by the next person touching it, so it has its
/// own test.</item>
/// </list>
///
/// <para>The payment invariant (at most one wage per employee per in-game day) also lives in
/// <c>PayShift</c>, so it is asserted here rather than by driving the work schedule.</para>
/// </summary>
public class PayrollSystemTests
{
    private const long Tick = 10;

    private static PayrollSystem Payroll(World world, EconomyContext economy, int? interval = null) =>
        new(world, economy, interval);

    private static void RunPeriodic(World world, EconomyContext economy, int payrollInterval, int ticks)
    {
        var registry = new SystemRegistry();
        registry.Register(new PayrollSystem(world, economy, payrollInterval));

        for (var tick = 1; tick <= ticks; tick++)
            registry.Update(new SimulationContext(tick, 1f / 20f));
    }

    private static Entity AddFundedCompany(World world, decimal balance) =>
        world.Create(CompanyAccount.Create(Money.FromUnits(balance), 0));

    /// <summary>One day's wage: the pay cycle is 90 in-game days at the default clock.</summary>
    private static Money DayWage(Money salaryPerCycle) => salaryPerCycle.Multiply(1m / 90m);

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void PayShift_PaysADayWageNetOfTaxAndPension()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var company = AddFundedCompany(world, 10_000m);
        var office = world.Create();
        var employee = world.Create(
            new Employee(company, office, "Dev", Money.FromUnits(1000m)),
            new Wallet(Money.Zero));

        Payroll(world, economy).PayShift(employee, Tick);

        var gross = DayWage(Money.FromUnits(1000m));
        var employeePension = gross.Multiply(economy.Options.EmployeePensionRate);
        var incomeTax = gross.Multiply(economy.Options.IncomeTaxRate);
        var employerPension = gross.Multiply(economy.Options.EmployerPensionRate);
        var net = gross - employeePension - incomeTax;

        Assert.Equal(net, world.Get<Wallet>(employee).Balance);
        Assert.Equal(gross - net, employeePension + incomeTax);
        Assert.Equal(incomeTax, economy.Government.Balance);
        Assert.Equal(employeePension + employerPension, economy.Pension.Balance);
        Assert.Equal(Money.FromUnits(10_000m) - (net + employeePension + incomeTax + employerPension),
            world.Get<CompanyAccount>(company).Balance);
        Assert.Equal(0, world.Get<CompanyAccount>(company).Arrears.Cents);
        Assert.False(world.Has<WageClaim>(employee));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void PayShift_PaysAtMostOncePerInGameDay()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var company = AddFundedCompany(world, 10_000m);
        var office = world.Create();
        var employee = world.Create(
            new Employee(company, office, "Dev", Money.FromUnits(1000m)),
            new Wallet(Money.Zero));
        var payroll = Payroll(world, economy);
        var day = economy.Clock.TicksPerDay;

        payroll.PayShift(employee, day + 1);
        var afterFirst = world.Get<Wallet>(employee).Balance;

        // A second attended shift in the SAME day does not pay again...
        payroll.PayShift(employee, day + 2);
        Assert.Equal(afterFirst, world.Get<Wallet>(employee).Balance);

        // ...but the next day does.
        payroll.PayShift(employee, 2 * day + 1);
        Assert.True(world.Get<Wallet>(employee).Balance > afterFirst);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void PayShift_AnInterruptedShiftPaysOnlyTheShareItWorked()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var company = AddFundedCompany(world, 10_000m);
        var office = world.Create();
        var employee = world.Create(
            new Employee(company, office, "Dev", Money.FromUnits(1000m)),
            new Wallet(Money.Zero));

        Payroll(world, economy).PayShift(employee, Tick, fraction: 0.5m);

        var half = DayWage(Money.FromUnits(1000m)).Multiply(0.5m);
        var expectedNet = half - half.Multiply(economy.Options.EmployeePensionRate)
                               - half.Multiply(economy.Options.IncomeTaxRate);
        Assert.Equal(expectedNet, world.Get<Wallet>(employee).Balance);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void ThePeriodicRun_DoesNotPayAWage_ItSettlesArrears()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var company = AddFundedCompany(world, 10_000m);
        var office = world.Create();
        var employee = world.Create(
            new Employee(company, office, "Dev", Money.FromUnits(1000m)),
            new Wallet(Money.Zero));

        RunPeriodic(world, economy, payrollInterval: 1, ticks: 5);

        // Wages post at shift end (PayShift). A periodic run that also paid would pay the town twice.
        Assert.Equal(Money.Zero, world.Get<Wallet>(employee).Balance);
        Assert.Equal(Money.FromUnits(10_000m), world.Get<CompanyAccount>(company).Balance);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void PayShift_ShortfallCreatesAClaimWithoutMintingMoney()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var company = AddFundedCompany(world, 0m);
        var office = world.Create();
        var employee = world.Create(
            new Employee(company, office, "Dev", Money.FromUnits(1000m)),
            new Wallet(Money.Zero));

        var before = economy.TotalMoneySupply();
        Payroll(world, economy).PayShift(employee, Tick);
        var after = economy.TotalMoneySupply();

        Assert.Equal(before, after);
        Assert.True(world.Has<WageClaim>(employee));
        Assert.True(world.Get<WageClaim>(employee).UnpaidNet.IsPositive);
        Assert.True(world.Get<CompanyAccount>(company).Arrears.IsPositive);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void ThePeriodicRun_SettlesArrearsOnceTheCompanyCanPay()
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var company = AddFundedCompany(world, 0m);
        var office = world.Create();
        var employee = world.Create(
            new Employee(company, office, "Dev", Money.FromUnits(1000m)),
            new Wallet(Money.Zero));

        Payroll(world, economy).PayShift(employee, Tick);
        Assert.True(world.Get<WageClaim>(employee).UnpaidNet.IsPositive);

        var account = world.Get<CompanyAccount>(company);
        account.Balance += Money.FromUnits(2000m);
        world.Get<CompanyAccount>(company) = account;

        RunPeriodic(world, economy, payrollInterval: 1, ticks: 1);

        Assert.Equal(0, world.Get<CompanyAccount>(company).Arrears.Cents);
        Assert.False(world.Has<WageClaim>(employee));
    }
}
