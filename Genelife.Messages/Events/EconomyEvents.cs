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

/// <summary>
/// One company's payroll pass (P1g extends it). <b>GrossCents</b> is the wages the pass paid and
/// <b>CashNeededCents</b> the payroll reserve it set on the account, and <b>CostsCents</b> is the employer's pension
/// contribution the pass added to the cycle's costs — three of the company account's figures that the account service
/// moves in the same pass and no fact stated. They are stated here, once per company per pass, rather than folded per
/// payslip: <c>wages_paid</c> is emitted per employee, and re-writing the company's document once per payslip in a
/// batch is the write cost the plan rules out (§3.1).
/// </summary>
public record PayrollCycleCompleted(
    ulong CompanyId,
    long GrossCents,
    long CashNeededCents,
    long BalanceCents,
    long Tick,
    long CostsCents = 0);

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
    long Tick,
    long RevenueLastCycleCents = 0,
    long WagesLastCycleCents = 0,
    long CostsLastCycleCents = 0,
    long InterestPaidLastCycleCents = 0,
    long RevenueThisCycleCents = 0,
    long WagesThisCycleCents = 0,
    long CostsThisCycleCents = 0,
    long InterestPaidThisCycleCents = 0,
    long TaxArrearsCents = 0,
    long LossCarryForwardCents = 0,
    long LossCarryForwardExpiresAtTick = 0);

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

/// <summary>
/// A company borrows (P1g extends it). The issue fact states every value <c>Loan</c> starts with: the
/// principal is <paramref name="AmountCents"/>, the outstanding balance starts at it, the term is the
/// cycle count the loan is repaid over — and <c>CyclesRemaining</c> starts at the term. <b>TermCycles</b> is
/// the one field nothing else carried: without it a reloaded loan cannot know how many cycles it has left,
/// and <c>CyclesRemaining</c> is what the credit system counts down.
/// </summary>
public record LoanIssued(
    ulong LoanId,
    ulong CompanyId,
    long AmountCents,
    decimal AnnualRate,
    long PaymentPerCycleCents,
    long Tick,
    int TermCycles = 0);

/// <summary>
/// A loan payment (P1g extends it). <see cref="OutstandingCents"/> is the balance after the payment,
/// interest included — the interest is accrued onto the balance and then paid out of it, so the after-value
/// is the only exact statement of what is left. <b>CyclesRemaining</b> is the other half of the loan's
/// countdown: nothing else states it, and a reloaded loan that cannot count its cycles pays forever.
/// </summary>
public record LoanPaymentMade(
    ulong LoanId,
    ulong CompanyId,
    long PaidCents,
    long InterestCents,
    long PrincipalCents,
    long OutstandingCents,
    long Tick,
    int CyclesRemaining = 0);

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

/// <summary>
/// A posting opens (P1g extends it). A <c>JobPosting</c> also carries the skill mask it requires and the
/// tick it was posted at; neither had a fact. <b>Seats</b> is not folded into the open-seat count here: the
/// seat fact that follows states that, so the count is a fold of seat movements from the start (see
/// <see cref="JobSeatReserved"/>) rather than a number the creation fact sets and the next one overrides.
/// </summary>
public record JobPostingOpened(
    ulong PostingId,
    ulong CompanyId,
    ulong OfficeId,
    string Position,
    long SalaryCents,
    int Seats,
    int RequirementFlags = 0,
    long Tick = 0);

/// <summary>
/// A posting closes (P1g extends it, and states what the fact already meant). Two different transitions
/// arrive through this one event: a posting that filled its last seat and is still a posting
/// (<c>Removed = false</c>), and a posting that was <b>destroyed</b> — closed by an admin, liquidated with its
/// company, or deleted with it (<c>Removed = true</c>). Only the fact knows which, and only the document can
/// carry the difference: the projection deletes a removed posting's document and keeps a filled one.
/// </summary>
public record JobPostingClosed(ulong PostingId, ulong CompanyId, long Tick = 0, bool Removed = false);

/// <summary>
/// A posting's open-seat count rose by <see cref="Seats"/> (P1g extends it). Every writer of
/// <c>JobPosting.OpenSeats</c> states its movement here — a posting opened, a posting resized up, a seat
/// re-posted after a resignation, a seat reserved for an arriving player — so the count is a fold of these
/// two facts and never a carried number. <see cref="TotalSeats"/> is the posting's seat total after the same
/// movement (0 when a writer written before P1g does not state it).
/// </summary>
public record JobSeatReserved(ulong PostingId, int Seats, int TotalSeats = 0);

/// <inheritdoc cref="JobSeatReserved"/>
/// <remarks>
/// "Released" means the open-seat count <b>fell</b>: a seat was filled by a hire, or the posting was resized
/// down. Both are the same movement of the same counter, which is why they share the fact.
/// </remarks>
public record JobSeatReleased(ulong PostingId, int Seats, int TotalSeats = 0);

/// <summary>
/// A posting's advertised salary changed (P1g). <c>JobPostingRepository.UpdateSalary</c> moved
/// <c>JobPosting.SalaryPerCycle</c> and no fact stated it — every other posting field has one.
/// </summary>
public record JobPostingSalaryAdjusted(ulong PostingId, ulong CompanyId, long SalaryCents, long Tick);

/// <summary>
/// A genos applies for a posting (P1g). An application is created by a tick-time hiring decision
/// (<c>HiringSystem.DecideApplications</c>) and nothing stated its creation, so a reloaded world could not
/// rebuild the pending applications its own hiring pass reads. <see cref="ApplicationId"/> is the
/// application's own identity — the pair (applicant, posting) is not one, because a rejected applicant may
/// apply to the same posting again and the world would then hold two applications for that pair.
/// </summary>
public record JobApplicationSubmitted(
    Guid ApplicationId,
    ulong ApplicantNetworkId,
    ulong PostingNetworkId,
    ulong CompanyNetworkId,
    string Position,
    float MatchScore,
    DateTime ApplicationDate,
    long Tick);

/// <summary>
/// An application's status changed (P1g): accepted by a hire, or rejected by the hiring pass, by the
/// posting's closure or by its company's liquidation. <see cref="Status"/> is the status after the change.
/// </summary>
public record JobApplicationResolved(
    Guid ApplicationId,
    ulong PostingNetworkId,
    ulong CompanyNetworkId,
    string Status,
    string Reason,
    long Tick);

/// <summary>
/// An application left the world (P1g). <c>HiringSystem.SweepResolvedApplications</c> destroys the oldest
/// resolved applications past <c>MaxResolvedApplications</c>, and <c>CompanyRepository.Delete</c> destroys a
/// deleted company's applications; neither stated it, so the projection could not delete their documents and
/// the load would resurrect every application the world had ever swept.
/// </summary>
public record JobApplicationRemoved(Guid ApplicationId, string Reason, long Tick);

public record CapitalInjected(ulong CompanyId, long AmountCents, long Tick);

/// <summary>
/// A company's solvency state after one pay-cycle evaluation (P1g). The account's <c>State</c>,
/// <c>StateChangedAtTick</c>, arrears, tax arrears, the arrears and insolvency cycle counters and the hiring
/// freeze are moved by <c>CompanySolvencySystem</c> (and by payroll, and by two admin commands) and <b>no fact
/// stated any of it</b>: a company could go Tight, Arrears, Insolvent or Bankrupt and leave no trace in the log
/// other than the restructure and liquidation facts, which fire only when there was something to restructure or
/// liquidate. This fact is the cycle's after-value, emitted once per company per cycle — the same shape
/// <c>unit_condition_assessed</c> has for a unit's monthly condition.
/// </summary>
public record CompanySolvencyAssessed(
    ulong CompanyId,
    string Solvency,
    long StateChangedTick,
    long ArrearsCents,
    long TaxArrearsCents,
    int ArrearsCycles,
    int InsolventCycles,
    bool HiringFrozen,
    long Tick);

/// <summary>
/// Revenue reached a company without passing through its own account service (P1g).
/// <c>CompanyAccountService.ApplySettlement(revenue: true)</c> credits rent, a home sale or a shop's takings
/// straight onto <c>RevenueThisCycle</c> because the payer already wrote the ledger leg — so the ledger fold
/// sees the cash but not that it was <b>revenue</b>. This fact states the revenue half; without it the cycle's
/// profit, and therefore the tax on it, is short by every settlement that went through that path.
/// </summary>
public record CompanyRevenueSettled(ulong CompanyId, long AmountCents, string Reference, long Tick);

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
