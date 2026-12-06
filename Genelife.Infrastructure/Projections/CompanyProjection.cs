using Genelife.Api.Models;
using Genelife.Components.Company;
using Genelife.Messages.Events;
using Genelife.Values;
using Marten;
using Marten.Events.Projections;

namespace Genelife.Api.Projections;

/// <summary>
/// The company fold (P1b's identity and name, P1g's whole account): every fact that creates, funds, bills,
/// taxes, freezes or liquidates a company, folded onto <see cref="CompanyDocument"/>. The columns it writes are
/// exactly what <c>WorldRestoreService</c> reads to build a <c>CompanyAccount</c> and a <c>CompanyName</c> without
/// the world snapshot.
///
/// <para>
/// <b>The balance is a fold of ledger legs.</b> <c>EconomyContext</c> wires <c>FinanceLedger.Sink</c> to
/// <c>ledger_entry_recorded</c>, and every company cash movement goes through
/// <c>CompanyAccountService</c>, whose own doc comment says it is the single mutation point that writes a ledger
/// entry for every debit and credit — so a company's balance is the sum of the legs it is a party to, not a
/// carried number. The one leg a document cannot see is the seeded capital, which is written <b>before</b> the
/// company's creation fact; that is why <c>company_created</c> states the opening balance
/// (<c>Genelife.Messages/Events/CompanyCreated.cs</c>).
/// </para>
///
/// <para>
/// <b>The cycle's figures are half delta, half after-value</b>, and which one a figure gets is what the fact that
/// moves it can honestly state:
/// </para>
/// <list type="bullet">
/// <item><b>deltas</b>, because each is an amount a fact already carries and nothing else moves it:
/// <c>company_revenue_booked</c> and <c>company_revenue_settled</c> into <c>RevenueThisCycle</c>,
/// <c>payroll_cycle_completed</c>'s gross into <c>WagesThisCycle</c> and its employer-pension cost into
/// <c>CostsThisCycle</c> (stated once per company per pass rather than per payslip: <c>wages_paid</c> fires per
/// employee and would rewrite this document once per employee), <c>office_cost_charged</c> into
/// <c>CostsThisCycle</c>, <c>loan_payment_made</c>'s interest into <c>InterestPaidThisCycle</c>,
/// <c>payroll_shortfall</c> into <c>Arrears</c>;</item>
/// <item><b>after-values</b> where a system recomputes instead of adding: <c>payroll_cycle_completed</c> states the
/// payroll reserve it just set, and <c>corporate_tax_assessed</c> states the cycle's close — the four last-cycle
/// figures, the four this-cycle counters it just zeroed, tax arrears, the loss carry-forward and its expiry, the
/// profit and the tax paid. A fold cannot reproduce those by arithmetic without re-deriving
/// <c>CorporateTaxSystem.RollCycleToDisplay</c> and its loss-carry-forward rules, which is exactly the kind of
/// second implementation that drifts; the fact that performs the roll states its result instead.</item>
/// </list>
///
/// <para>
/// <b>The solvency state had no fact at all.</b> <c>CompanySolvencySystem</c> moves a company between Healthy,
/// Tight, Arrears, Insolvent and Bankrupt every cycle and emits only <c>company_restructured</c> and
/// <c>company_liquidated</c>, which fire when there was something to restructure or liquidate — so a company that
/// went Tight and back, or spent cycles insolvent without reaching liquidation, left no trace. P1g emits
/// <c>company_solvency_assessed</c> once per company per cycle with the whole solvency half as after-values, the
/// same shape <c>unit_condition_assessed</c> has for a housing unit's monthly condition. <c>company_liquidated</c>
/// still states the bankruptcy it performs.
/// </para>
/// </summary>
public partial class CompanyProjection : EventProjection
{
    /// <summary>
    /// A company came into being, with the balance it was seeded with. The account's opening solvency is derived
    /// here rather than carried: <c>CompanyAccount.Create</c> sets <c>Healthy</c> for a positive opening balance and
    /// <c>Tight</c> otherwise, and nothing else can be true at a company's birth.
    /// </summary>
    public Task Project(CompanyCreated e, IDocumentOperations ops)
    {
        if (e.NetworkId == 0)
            return Task.CompletedTask;

        var opening = new Money(e.OpeningBalanceCents);

        ops.Store(new CompanyDocument
        {
            Id = DocumentIds.ForNetworkId(e.NetworkId),
            NetworkId = (long)e.NetworkId,
            Name = e.Name,
            Balance = opening.Units,
            Solvency = opening.IsPositive
                ? nameof(CompanySolvency.Healthy)
                : nameof(CompanySolvency.Tight),
            StateChangedAtTick = e.Tick,
            HasAccount = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        return Task.CompletedTask;
    }

    public Task Project(CompanyDeleted e, IDocumentOperations ops)
    {
        if (e.NetworkId == 0)
            return Task.CompletedTask;

        ops.Delete<CompanyDocument>(DocumentIds.ForNetworkId(e.NetworkId));
        return Task.CompletedTask;
    }

    /// <summary>
    /// One ledger leg. A company's cash is the fold of the legs it is a party to — the paying side leaves the
    /// account, the receiving side enters it — and this is the only place <c>Balance</c> moves after creation.
    /// A leg whose two sides are the same company nets to nothing and is skipped rather than written twice.
    /// </summary>
    public async Task Project(LedgerEntryRecorded e, IDocumentOperations ops)
    {
        if (e.AmountCents <= 0 || e.FromNetworkId == e.ToNetworkId)
            return;

        var amount = new Money(e.AmountCents).Units;

        if (e.FromNetworkId is { } from)
            await Update(ops, from, document => document.Balance -= amount);

        if (e.ToNetworkId is { } to)
            await Update(ops, to, document => document.Balance += amount);
    }

    public Task Project(EmployeeHired e, IDocumentOperations ops) =>
        Update(ops, e.CompanyId, document => document.EmployeeCount++);

    public Task Project(EmployeeFired e, IDocumentOperations ops) =>
        Update(ops, e.CompanyId, document => document.EmployeeCount--);

    public Task Project(EmployeeResigned e, IDocumentOperations ops) =>
        Update(ops, e.CompanyId, document => document.EmployeeCount--);

    /// <summary>
    /// One payroll cycle: the reserve the payroll pass just set (<c>CashNeededCents</c>) and the gross wages it
    /// paid (<c>GrossCents</c>). The employer's pension half is not here — it rides each employee's
    /// <c>wages_paid</c>, which is the fact that states the amount.
    /// </summary>
    public Task Project(PayrollCycleCompleted e, IDocumentOperations ops) =>
        Update(ops, e.CompanyId, document =>
        {
            document.ReservedForPayroll = new Money(e.CashNeededCents).Units;
            document.WagesThisCycle += new Money(e.GrossCents).Units;
            document.CostsThisCycle += new Money(e.CostsCents).Units;
        });

    /// <summary>The wages a cycle could not fund: the arrears the payroll pass just added.</summary>
    public Task Project(PayrollShortfall e, IDocumentOperations ops) =>
        Update(ops, e.CompanyId, document =>
            document.Arrears += new Money(e.UnpaidCents).Units);

    /// <summary>Arrears paid down, clamped at zero exactly as <c>PayrollSystem.PayArrears</c> clamps the account.</summary>
    public Task Project(WageArrearsSettled e, IDocumentOperations ops) =>
        Update(ops, e.CompanyId, document =>
            document.Arrears = Math.Max(0m, document.Arrears - new Money(e.AmountCents).Units));

    /// <summary>Consumer demand settled into the company's revenue at the pay cycle.</summary>
    public Task Project(CompanyRevenueBooked e, IDocumentOperations ops) =>
        Update(ops, e.CompanyId, document =>
            document.RevenueThisCycle += new Money(e.AmountCents).Units);

    /// <summary>
    /// Revenue that reached the company without passing through its account service (rent, a home sale, a shop's
    /// takings): the payer wrote the ledger leg, so the balance is already folded, but nothing said it was revenue.
    /// </summary>
    public Task Project(CompanyRevenueSettled e, IDocumentOperations ops) =>
        Update(ops, e.CompanyId, document =>
            document.RevenueThisCycle += new Money(e.AmountCents).Units);

    /// <summary>
    /// The monthly office-cost pass: the cost of this cycle, and the part of it the company could not pay, which the
    /// pass adds to the account's <c>Arrears</c> in the same breath (the fact carries both the total and the paid
    /// part, so the unpaid remainder is the arrears it added).
    /// </summary>
    public Task Project(OfficeCostCharged e, IDocumentOperations ops) =>
        Update(ops, e.CompanyId, document =>
        {
            document.CostsThisCycle += new Money(e.TotalCents).Units;
            document.Arrears += new Money(Math.Max(0, e.TotalCents - e.PaidCents)).Units;
        });

    /// <summary>The interest half of a loan payment is an interest cost of this cycle.</summary>
    public Task Project(LoanPaymentMade e, IDocumentOperations ops) =>
        Update(ops, e.CompanyId, document =>
            document.InterestPaidThisCycle += new Money(e.InterestCents).Units);

    /// <summary>
    /// The cycle closes: every figure the roll computed, as after-values. The profit and the tax paid are the same
    /// two the fact already carried.
    /// </summary>
    public Task Project(CorporateTaxAssessed e, IDocumentOperations ops) =>
        Update(ops, e.CompanyId, document =>
        {
            document.RevenueLastCycle = new Money(e.RevenueLastCycleCents).Units;
            document.WagesLastCycle = new Money(e.WagesLastCycleCents).Units;
            document.CostsLastCycle = new Money(e.CostsLastCycleCents).Units;
            document.InterestPaidLastCycle = new Money(e.InterestPaidLastCycleCents).Units;
            document.RevenueThisCycle = new Money(e.RevenueThisCycleCents).Units;
            document.WagesThisCycle = new Money(e.WagesThisCycleCents).Units;
            document.CostsThisCycle = new Money(e.CostsThisCycleCents).Units;
            document.InterestPaidThisCycle = new Money(e.InterestPaidThisCycleCents).Units;
            document.TaxArrears = new Money(e.TaxArrearsCents).Units;
            document.LossCarryForward = new Money(e.LossCarryForwardCents).Units;
            document.LossCarryForwardExpiresAtTick = e.LossCarryForwardExpiresAtTick;
            document.LastProfit = new Money(e.ProfitCents).Units;
            document.LastTaxPaid = new Money(e.TaxPaidCents).Units;
        });

    /// <summary>One cycle's solvency evaluation: the whole solvency half, as after-values.</summary>
    public Task Project(CompanySolvencyAssessed e, IDocumentOperations ops) =>
        Update(ops, e.CompanyId, document =>
        {
            document.Solvency = e.Solvency;
            document.StateChangedAtTick = e.StateChangedTick;
            document.Arrears = new Money(e.ArrearsCents).Units;
            document.TaxArrears = new Money(e.TaxArrearsCents).Units;
            document.ArrearsCycles = e.ArrearsCycles;
            document.InsolventCycles = e.InsolventCycles;
            document.HiringFrozen = e.HiringFrozen;
        });

    /// <summary>
    /// The liquidation waterfall: the company is bankrupt, its arrears are cleared and what is left of its tax
    /// arrears is the fact's own after-value. The balance and the claims paid are ledger legs and fold there.
    /// </summary>
    public Task Project(CompanyLiquidated e, IDocumentOperations ops) =>
        Update(ops, e.CompanyId, document =>
        {
            document.Solvency = nameof(CompanySolvency.Bankrupt);
            document.StateChangedAtTick = e.Tick;
            document.Arrears = 0m;
            document.TaxArrears = new Money(e.TaxArrearsCents).Units;
        });

    // ---- helpers -------------------------------------------------------------------------------------

    /// <summary>Applies one change to a company's document, skipping a company the fold has no row for.</summary>
    private static async Task Update(IDocumentOperations ops, ulong companyId, Action<CompanyDocument> update)
    {
        if (companyId == 0)
            return;

        var document = await ops.LoadAsync<CompanyDocument>(DocumentIds.ForNetworkId(companyId));
        if (document is null)
            return;

        update(document);
        document.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(document);
    }
}
