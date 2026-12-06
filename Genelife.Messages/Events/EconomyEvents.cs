namespace Genelife.Messages.Events;

/// <summary>
/// One pay cycle's payslip for one employee (GLF-66). Every field in <c>docs/payslip.md</c> §1 is here:
/// employer, gross, income tax withheld, the EMPLOYEE pension withheld on its own (never folded with the
/// employer's contribution, which is a company cost, not a deduction), net, the tick it was paid at, and
/// the part-paid remainder the cycle owed but could not fund. The period is the in-game day the wage
/// belongs to, derived from <see cref="Tick"/>; see <c>docs/payslip.md</c> §1 and §6.
/// </summary>
public record WagesPaid(
    ulong CompanyId,
    ulong GenosId,
    long GrossCents,
    long NetCents,
    long TaxCents,
    long EmployeePensionCents,
    long EmployerPensionCents,
    long UnpaidGrossCents,
    long UnpaidNetCents,
    long Tick);

public record WagesDeferred(
    ulong CompanyId,
    ulong GenosId,
    long UnpaidGrossCents,
    long UnpaidNetCents,
    long Tick);

public record PayrollShortfall(
    ulong CompanyId,
    long UnpaidCents,
    long BalanceCents,
    long Tick);

public record PayrollCycleCompleted(
    ulong CompanyId,
    long GrossCents,
    long CashNeededCents,
    long BalanceCents,
    long Tick);

public record WageArrearsSettled(
    ulong CompanyId,
    ulong GenosId,
    long AmountCents,
    long Tick);

/// <summary>An employment ends by resignation (P1c adds the tick, so the loader can date the end).</summary>
public record EmployeeResigned(ulong CompanyId, ulong GenosId, long Tick = 0);

public record BasicIncomeBatchPaid(int Recipients, long TotalCents, long Tick);

public record ConsumerSpendingBatchCompleted(int Households, long SpentCents, long UnmetCents, long Tick);

public record PurchaseBooked(
    ulong GenosId,
    ulong CompanyId,
    string Category,
    long AmountCents,
    long Tick);

public record UnmetDemandRecorded(int Households, long TotalCents, long Tick);

public record CompanyRevenueBooked(
    ulong CompanyId,
    long AmountCents,
    long Tick,
    string CategoryBreakdown);

public record OfficeCostCharged(
    ulong CompanyId,
    long TotalCents,
    long PaidCents,
    long Tick);

public record CorporateTaxDeferred(ulong CompanyId, long TaxCents, long Tick);

public record CorporateTaxAssessed(
    ulong CompanyId,
    long ProfitCents,
    long TaxPaidCents,
    long Tick);

public record RecruitmentFeeCharged(
    ulong CompanyId,
    ulong GenosId,
    long FeeCents,
    long Tick);

public record CompanyRestructured(ulong CompanyId, string Actions, long Tick);

public record CompanyLiquidated(
    ulong CompanyId,
    long ClaimsPaidCents,
    long WrittenOffCents,
    long TaxArrearsCents,
    long Tick);

public record SavingsDeposited(ulong GenosId, long AmountCents, long Tick);

public record SavingsWithdrawn(ulong GenosId, long AmountCents, long Tick);

public record SavingsInterestPaid(ulong GenosId, long AmountCents, long Tick);

public record LoanIssued(
    ulong LoanId,
    ulong CompanyId,
    long AmountCents,
    decimal AnnualRate,
    long PaymentPerCycleCents,
    long Tick);

public record LoanPaymentMade(
    ulong LoanId,
    ulong CompanyId,
    long PaidCents,
    long InterestCents,
    long PrincipalCents,
    long OutstandingCents,
    long Tick);

public record LoanPaymentMissed(
    ulong LoanId,
    ulong CompanyId,
    int MissedPayments,
    long Tick);

public record LoanDefaulted(ulong LoanId, ulong CompanyId, long Tick);

public record LedgerEntryRecorded(
    Guid TransactionId,
    long Tick,
    string Kind,
    ulong? FromNetworkId,
    ulong? ToNetworkId,
    long AmountCents,
    string Reference,
    string? Memo);

public record OfficeCreated(
    ulong OfficeId,
    ulong CompanyId,
    string Name,
    int Capacity,
    long OperatingCostCents);

public record OfficeUpdated(ulong OfficeId, string Name, int Capacity, long OperatingCostCents);

public record OfficeClosed(ulong OfficeId);

public record JobPostingOpened(
    ulong PostingId,
    ulong CompanyId,
    ulong OfficeId,
    string Position,
    long SalaryCents,
    int Seats);

public record JobPostingClosed(ulong PostingId, ulong CompanyId);

public record JobSeatReserved(ulong PostingId, int Seats);

public record JobSeatReleased(ulong PostingId, int Seats);

public record CapitalInjected(ulong CompanyId, long AmountCents, long Tick);

public record EconomySnapshotTaken(
    long Tick,
    int Year,
    long HouseholdCashCents,
    long HouseholdSavingsCents,
    long CompanyCashCents,
    long CompanyDebtCents,
    long PensionFundCents,
    long GovernmentFundCents,
    long TotalMoneySupplyCents,
    long WagesPaidCents,
    long RevenueCents,
    long TaxCents,
    long ArrearsCents,
    decimal UnemploymentRate,
    decimal VacancyRate,
    decimal WageShare,
    decimal Gini,
    int BankruptCompanies);
