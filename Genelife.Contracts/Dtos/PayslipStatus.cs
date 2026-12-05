namespace Genelife.Api.DTOs;

/// <summary>
/// One pay cycle's payslip (GLF-66), the read of the <c>WagesPaid</c> event that carries every field in
/// <c>docs/payslip.md</c> §1. Money is in cents, like every other player money surface.
///
/// <para><b>Two fields that are not the same thing.</b> <see cref="EmployeePensionCents"/> is money
/// withheld from the employee; <see cref="EmployerPensionCents"/> is the company's own contribution on
/// top of gross — a cost, never a deduction. They were one folded field before this read existed, which
/// would have printed an employer cost as money the employee lost.</para>
///
/// <para><b>The remainder is part of the document.</b> <see cref="UnpaidGrossCents"/> and
/// <see cref="UnpaidNetCents"/> are what this cycle owed but the company could not fund, carried with the
/// payment instead of being inferred later. A payslip that omits them is wrong in exactly the cycle it
/// exists to explain.</para>
/// </summary>
/// <param name="EmployerNetworkId">The company that funded the wage.</param>
/// <param name="PeriodDay">The in-game day the wage belongs to (GLF-67: the day is the posting period).</param>
/// <param name="GrossCents">Contracted pay for the cycle, before withholding and before any shortfall.</param>
/// <param name="IncomeTaxCents">Income tax withheld from the employee.</param>
/// <param name="EmployeePensionCents">Pension withheld from the employee — employee side only.</param>
/// <param name="EmployerPensionCents">The employer's pension contribution: a company cost, not a deduction.</param>
/// <param name="NetCents">What reached the wallet.</param>
/// <param name="UnpaidGrossCents">Part of the cycle's gross that could not be funded.</param>
/// <param name="UnpaidNetCents">Part of the cycle's net that could not be funded.</param>
/// <param name="PaidAtTick">The tick the credit happened.</param>
public sealed record PayslipStatus(
    ulong EmployerNetworkId,
    long PeriodDay,
    long GrossCents,
    long IncomeTaxCents,
    long EmployeePensionCents,
    long EmployerPensionCents,
    long NetCents,
    long UnpaidGrossCents,
    long UnpaidNetCents,
    long PaidAtTick);

/// <summary>
/// The caller's own payslip window (GLF-66), newest first. The wire carries whose document this is so an
/// empty list is unambiguous: a life with no pay cycles HAS a payslip list, it is just empty.
/// </summary>
public sealed record PlayerPayslipsStatus(
    ulong GenosNetworkId,
    IReadOnlyList<PayslipStatus> Payslips);
