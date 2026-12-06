using Genelife.Api.DTOs;

namespace Genelife.Api.Models;

/// <summary>
/// One company's state (P1g, <c>docs/plans/event-sourced-world-state.md</c> §5): identity and name, and the
/// whole <c>CompanyAccount</c> — cash, the payroll reserve, the cycle counters, arrears and tax arrears, the
/// loss carry-forward, the solvency state and its cycle counters.
///
/// <para>
/// <b>Where each column comes from.</b> This document became the company's carrier in P1g, so every column
/// names its fact (<c>Genelife.Infrastructure/Projections/CompanyProjection.cs</c>): identity and name from
/// <c>company_created</c>, the cash from a <b>fold of ledger legs</b> (<c>ledger_entry_recorded</c>, plus the
/// opening balance the creation fact states because the seeded capital's ledger leg is written before the
/// company exists), the payroll reserve and the wage and employer-pension counters from
/// <c>payroll_cycle_completed</c> / <c>wages_paid</c>, revenue from <c>company_revenue_booked</c> and
/// <c>company_revenue_settled</c>, office costs from <c>office_cost_charged</c>, loan interest from
/// <c>loan_payment_made</c>, arrears from <c>payroll_shortfall</c> / <c>wage_arrears_settled</c>, the cycle
/// roll (last-cycle figures, the zeroed this-cycle counters, tax arrears and the loss carry-forward) from
/// <c>corporate_tax_assessed</c>, the solvency state and its counters from <c>company_solvency_assessed</c>,
/// and bankruptcy from <c>company_liquidated</c>.
/// </para>
///
/// <para>
/// <b>Money in this document is in units, not cents</b> — unlike the housing and player documents, and on
/// purpose: these columns are also the company read model's row (<see cref="ToCompanyStatus"/>, the
/// <c>/api/companies</c> routes), and one unit convention per document beats two. The conversion is exact in
/// both directions (<see cref="Money"/> is integer cents and a cent is two decimal places), so the account the
/// loader rebuilds is the account the world had.
/// </para>
///
/// <para>
/// <b>Two columns are not entity state and are refreshed by the world save, not folded</b>:
/// <see cref="EmployeeCount"/> (which the projection also keeps, from <c>employee_hired</c> /
/// <c>employee_fired</c>) and <see cref="OfficeCount"/>. They are display values on the company read model, they
/// are not read by the loader, and the save refresh copies them onto the stored row without touching anything
/// the fold owns (<c>WorldSaveService.SaveBatchAsync</c>).
/// </para>
/// </summary>
public class CompanyDocument
{
    public Guid Id { get; set; }
    public long NetworkId { get; set; }
    public string Name { get; set; } = string.Empty;

    /// <summary>The read model's employee count (<c>employee_hired</c> / <c>employee_fired</c>; refreshed by the world save).</summary>
    public int EmployeeCount { get; set; }

    /// <summary>The read model's open-office count, refreshed by the world save. The loader derives nothing from it.</summary>
    public int OfficeCount { get; set; }

    // ---- CompanyAccount: cash and the cycle counters ------------------------------------------------

    /// <summary>
    /// <c>CompanyAccount.Balance</c> — a <b>fold of ledger legs</b>: the opening balance
    /// <c>company_created</c> states, then every <c>ledger_entry_recorded</c> for which this company is the
    /// paying or receiving side.
    /// </summary>
    public decimal Balance { get; set; }

    /// <summary><c>CompanyAccount.ReservedForPayroll</c> — <c>payroll_cycle_completed</c>'s cash-needed after-value.</summary>
    public decimal ReservedForPayroll { get; set; }

    /// <summary><c>CompanyAccount.RevenueLastCycle</c> — <c>corporate_tax_assessed</c>'s after-value (the roll).</summary>
    public decimal RevenueLastCycle { get; set; }

    /// <summary><c>CompanyAccount.WagesLastCycle</c> — <c>corporate_tax_assessed</c>'s after-value (the roll).</summary>
    public decimal WagesLastCycle { get; set; }

    /// <summary><c>CompanyAccount.CostsLastCycle</c> — <c>corporate_tax_assessed</c>'s after-value (the roll).</summary>
    public decimal CostsLastCycle { get; set; }

    /// <summary><c>CompanyAccount.InterestPaidLastCycle</c> — <c>corporate_tax_assessed</c>'s after-value (the roll).</summary>
    public decimal InterestPaidLastCycle { get; set; }

    /// <summary>
    /// <c>CompanyAccount.RevenueThisCycle</c> — the deltas <c>company_revenue_booked</c> and
    /// <c>company_revenue_settled</c> carry, reset to zero by <c>corporate_tax_assessed</c>'s after-value.
    /// </summary>
    public decimal RevenueThisCycle { get; set; }

    /// <summary><c>CompanyAccount.WagesThisCycle</c> — <c>payroll_cycle_completed</c>'s gross, reset by the roll.</summary>
    public decimal WagesThisCycle { get; set; }

    /// <summary>
    /// <c>CompanyAccount.CostsThisCycle</c> — the employer's pension half of every <c>wages_paid</c> plus
    /// <c>office_cost_charged</c>'s total, reset by the roll.
    /// </summary>
    public decimal CostsThisCycle { get; set; }

    /// <summary><c>CompanyAccount.InterestPaidThisCycle</c> — <c>loan_payment_made</c>'s interest, reset by the roll.</summary>
    public decimal InterestPaidThisCycle { get; set; }

    // ---- CompanyAccount: arrears, tax and carry-forward ---------------------------------------------

    /// <summary><c>CompanyAccount.Arrears</c> — <c>payroll_shortfall</c> in, <c>wage_arrears_settled</c> out, zeroed by <c>company_liquidated</c>.</summary>
    public decimal Arrears { get; set; }

    /// <summary><c>CompanyAccount.TaxArrears</c> — <c>corporate_tax_assessed</c>'s and <c>company_liquidated</c>'s after-value.</summary>
    public decimal TaxArrears { get; set; }

    /// <summary><c>CompanyAccount.LossCarryForward</c> — <c>corporate_tax_assessed</c>'s after-value.</summary>
    public decimal LossCarryForward { get; set; }

    /// <summary><c>CompanyAccount.LossCarryForwardExpiresAtTick</c> — <c>corporate_tax_assessed</c>'s after-value.</summary>
    public long LossCarryForwardExpiresAtTick { get; set; }

    /// <summary><c>CompanyAccount.LastProfit</c> — <c>corporate_tax_assessed</c>'s profit.</summary>
    public decimal LastProfit { get; set; }

    /// <summary><c>CompanyAccount.LastTaxPaid</c> — <c>corporate_tax_assessed</c>'s tax paid.</summary>
    public decimal LastTaxPaid { get; set; }

    // ---- CompanyAccount: solvency -------------------------------------------------------------------

    /// <summary><c>CompanyAccount.State</c> as the enum's name (<c>company_solvency_assessed</c>, <c>company_liquidated</c>).</summary>
    public string Solvency { get; set; } = string.Empty;

    /// <summary><c>CompanyAccount.StateChangedAtTick</c> — <c>company_solvency_assessed</c>'s after-value.</summary>
    public long StateChangedAtTick { get; set; }

    /// <summary><c>CompanyAccount.ArrearsCycles</c> — <c>company_solvency_assessed</c>'s after-value.</summary>
    public int ArrearsCycles { get; set; }

    /// <summary><c>CompanyAccount.InsolventCycles</c> — <c>company_solvency_assessed</c>'s after-value.</summary>
    public int InsolventCycles { get; set; }

    /// <summary><c>CompanyAccount.HiringFrozen</c> — <c>company_solvency_assessed</c>'s after-value.</summary>
    public bool HiringFrozen { get; set; }

    /// <summary>
    /// True on a company the fold has given an account — that is, every company a <c>company_created</c>
    /// opened. The loader refuses a company document without one, which is what the snapshot's
    /// <c>HasAccount</c> flag meant.
    /// </summary>
    public bool HasAccount { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public CompanyStatus ToCompanyStatus()
    {
        return new CompanyStatus
        {
            NetworkId = (ulong)NetworkId,
            Name = Name,
            EmployeeCount = EmployeeCount,
            OfficeCount = OfficeCount,
            Balance = Balance,
            ReservedForPayroll = ReservedForPayroll,
            Arrears = Arrears,
            RevenueLastCycle = RevenueLastCycle,
            WagesLastCycle = WagesLastCycle,
            Solvency = Solvency
        };
    }
}
