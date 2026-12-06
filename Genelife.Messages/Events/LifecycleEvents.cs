namespace Genelife.Messages.Events;

/// <summary>
/// The genos aged (P1c): the new age, its tick count, and — added in P1c — the tick it aged at, which is
/// <c>Lifecycle.LastAgedTick</c>. Without it the loader could not tell when a genos last aged, and the
/// field would come from the world snapshot only.
/// </summary>
public sealed record GenosAged(ulong GenosNetworkId, int Age, long AgeTicks, long Tick = 0);

public sealed record MaxAgeReached(ulong GenosNetworkId, int Age);

public sealed record LifeStageChanged(
    ulong GenosNetworkId,
    string From,
    string To,
    string Cause,
    long Tick);

public sealed record HouseholdIncomeChanged(ulong HouseholdNetworkId, long Tick);

public sealed record StudentEnrolled(ulong GenosNetworkId, ulong SchoolNetworkId, long Tick);

public sealed record StudentUnenrolled(ulong GenosNetworkId, long Tick);

public sealed record SchoolCapacityReached(ulong SchoolNetworkId, int Capacity, long Tick);

public sealed record SkillMilestoneReached(ulong GenosNetworkId, string Skill, float Proficiency, long Tick);

public sealed record StudentGraduated(ulong GenosNetworkId, int SkillMask, long DesiredSalaryCents, long Tick);

public sealed record ShiftStarted(ulong GenosNetworkId, ulong OfficeNetworkId, long Tick);

public sealed record ShiftEnded(ulong GenosNetworkId, ulong OfficeNetworkId, long Tick);

public sealed record ShiftInterrupted(ulong GenosNetworkId, string Reason, long Tick);

/// <summary>
/// The month's attendance and performance review for one employee (P1c). Extended in P1c with the
/// counters the loader needs to rebuild <c>EmploymentRecord</c>: the record's tenure, its consecutive
/// low months, its high-performance months and its interruptions. They are computed in the same review
/// loop that emits this event and stated by no other fact.
/// </summary>
public sealed record AttendanceRecorded(
    ulong GenosNetworkId,
    float Attendance,
    int ShiftsCompleted,
    int ShiftsExpected,
    long Tick,
    int TenureCycles = 0,
    int ConsecutiveLowMonths = 0,
    int HighPerformanceMonths = 0,
    int Interruptions = 0);

public sealed record PerformanceReview(ulong GenosNetworkId, float Performance, int Warnings, long Tick);

public sealed record EmployeeWarned(ulong GenosNetworkId, int Warnings, float Performance, long Tick);

public sealed record PromotionGranted(ulong GenosNetworkId, string From, string To, long SalaryCents, long Tick);

public sealed record SalaryAdjusted(ulong GenosNetworkId, long PreviousSalaryCents, long SalaryCents, string Reason, long Tick);

public sealed record DemotionApplied(ulong GenosNetworkId, string From, string To, long SalaryCents, long Tick);

public sealed record EmployeeRetired(ulong GenosNetworkId, ulong CompanyNetworkId, string Position, long Tick);

public sealed record Retired(ulong GenosNetworkId, int Age, long MonthlyPensionCents, long Tick);

public sealed record PensionPaid(ulong GenosNetworkId, long AmountCents, bool FromFund, long Tick);

public sealed record PensionReduced(ulong GenosNetworkId, long DueCents, long PaidCents, long Tick);

public sealed record PensionFundTopUp(long AmountCents, long FundBalanceCents, long Tick);

public sealed record PensionAccrued(ulong GenosNetworkId, long EmployeeCents, long EmployerCents, int Cycles, long Tick);

public sealed record PensionFundYieldCredited(long AmountCents, long FundBalanceCents, long Tick);

public sealed record HealthDeclined(ulong GenosNetworkId, float Health, float DeclineRate, long Tick);

public sealed record MedicalCarePurchased(ulong GenosNetworkId, long CostCents, long Tick);

public sealed record CareNeeded(ulong GenosNetworkId, float Health, long Tick);

public sealed record HealthRestored(ulong GenosNetworkId, float Health, long Tick);

public sealed record GenosDied(
    ulong GenosNetworkId,
    string Name,
    int Age,
    string Cause,
    ulong EmployerNetworkId,
    ulong HouseholdNetworkId,
    long WealthCents,
    long Tick);

/// <summary>
/// An estate is queued for settlement (P1n): the <b>whole</b> <c>EstateRequest</c> the estate queue carries, not
/// just the death it is for. Until P1n the fact named only the genos and the tick, so a load replayed the queue out
/// of the world snapshot; the request is not derivable at load either — the heir list is the death pass's decision
/// (<c>HeirResolver</c> resolves it after the partnerships have ended, so re-deriving it later would answer a
/// different question) and the household's arrears are read once, at the death, as the estate's debts. Everything
/// the settlement reads is stated here, and <see cref="EstateSettled"/> closes it.
///
/// <para>
/// A defaulted field (a name of "", an arrears of 0) is a <i>stated</i> zero, not a missing one: the death pass
/// always has these values, and the estate family is not a family where a zero is ambiguous (a household that owes
/// nothing owes nothing).
/// </para>
/// </summary>
public sealed record EstateSettlementRequested(
    ulong GenosNetworkId,
    long Tick,
    ulong HouseholdNetworkId = 0,
    ulong UnitNetworkId = 0,
    ulong OwnedUnitNetworkId = 0,
    string Name = "",
    int Age = 0,
    string Cause = "Other",
    long HouseholdRentArrearsCents = 0,
    long HouseholdUtilityArrearsCents = 0,
    ulong[]? Heirs = null);

public sealed record EstateSettled(
    ulong GenosNetworkId,
    long AssetsCents,
    long DebtsCents,
    long FuneralCents,
    long TaxCents,
    long DistributedCents,
    long EscheatCents,
    int Heirs,
    long Tick);

public sealed record InheritancePaid(ulong GenosNetworkId, ulong HeirNetworkId, long AmountCents, long Tick);

public sealed record EscheatRecorded(ulong GenosNetworkId, long AmountCents, long Tick);

public sealed record UnemploymentStarted(ulong GenosNetworkId, long BenefitCents, int MaxCycles, bool Eligible, long Tick);

public sealed record BenefitPaid(ulong GenosNetworkId, long AmountCents, int Cycle, int MaxCycles, long Tick);

public sealed record BenefitExhausted(ulong GenosNetworkId, long Tick);

public sealed record UnemploymentEnded(ulong GenosNetworkId, string Reason, long Tick);

public sealed record ImmigrantArrived(ulong GenosNetworkId, int Age, long StartingCashCents, long Tick);

public sealed record ImmigrationPaused(string Reason, long Tick);

/// <summary>
/// Emitted when the continuity backstop lifts an unemployment pause — the town
/// fell below its continuity floor, so arrivals resume even though the labour
/// market is still tight. Observable so the override is never silent.
/// </summary>
public sealed record ImmigrationResumed(string Reason, int Population, int Floor, long Tick);

public sealed record ArrivalCancelled(string Name, int Age, long Tick);

public sealed record PopulationGenerated(int Total, int Education, int Work, int Retirement, int Elderly, int Schools, long Tick);

public sealed record PopulationHealthCheck(string Name, string Level, string Detail);
