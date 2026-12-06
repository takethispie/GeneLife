namespace Genelife.Messages.Events;

public record PropertyCreated(
    ulong PropertyId,
    ulong OwnerId,
    string Name,
    string District,
    int Units,
    string Tier,
    long Tick);

public record PropertyUpdated(ulong PropertyId, string Name, float Condition, long UpkeepCents);

public record HousingUnitUpdated(
    ulong UnitId,
    string Tier,
    int Capacity,
    long BaseRentCents,
    float Condition,
    bool IsVacant);

/// <summary>
/// A household took a unit: the tenure, the rent and the move-in tick the lease is charged from.
///
/// <para>
/// <b>P1d:</b> <paramref name="ResetArrears"/> states whether the assignment also zeroed the household's rent
/// and utility arrears. <c>HousingAllocator.TryAssign</c> resets them only when its own callers ask it to
/// (a voluntary move keeps them), so the flag is the transition the household's document folds; without it a
/// load could not tell "this household has no arrears" from "this household kept them". <c>null</c> means the
/// fact predates P1d and states nothing — the fold then leaves the arrears the arrears facts state, rather
/// than inventing a reset.
/// </para>
/// </summary>
public record TenancyStarted(
    ulong HouseholdId,
    ulong UnitId,
    ulong LandlordId,
    string Tenure,
    long MonthlyRentCents,
    long Tick,
    bool? ResetArrears = null);

/// <summary>
/// Rent was posted and (at least partly) paid. <paramref name="ArrearsCents"/> is the household's rent arrears
/// <b>after</b> the posting: once the current rent is paid, whatever arrears remain are settled out of pooled
/// cash too, and how much of them could be settled depends on which members had money — it is not derivable
/// from this fact's other fields. <c>null</c> means the fact predates P1d and states no after-value.
/// </summary>
public record RentPaid(
    ulong HouseholdId,
    ulong UnitId,
    ulong LandlordId,
    long AmountCents,
    long Tick,
    long? ArrearsCents = null);

public record RentMissed(
    ulong HouseholdId,
    ulong UnitId,
    long DueCents,
    long PaidCents,
    int ArrearsCycles,
    long Tick);

public record RentArrearsCleared(ulong HouseholdId, long Tick);

public record LateFeeApplied(ulong HouseholdId, long FeeCents, int ArrearsCycles, long Tick);

/// <summary>
/// The monthly utility bill was posted and paid. <paramref name="ArrearsCents"/> is the household's utility
/// arrears <b>after</b> the posting, for the same reason as <see cref="RentPaid"/> — the arrears are settled
/// from pooled cash, so the leftover is not derivable. <c>null</c> means the fact predates P1d (P1d).
/// </summary>
public record UtilityBillPaid(
    ulong HouseholdId,
    ulong UnitId,
    long AmountCents,
    long Tick,
    long? ArrearsCents = null);

public record UtilityArrearsRecorded(
    ulong HouseholdId,
    long DueCents,
    long PaidCents,
    long ArrearsCents,
    long Tick);

public record MaintenancePaid(
    ulong PropertyId,
    ulong PayerId,
    long AmountCents,
    bool IsMunicipality,
    long Tick);

public record MaintenanceSkipped(
    ulong PropertyId,
    ulong PayerId,
    long DueCents,
    long PaidCents,
    long Tick);

public record UnitCondemned(ulong PropertyId, ulong UnitId, float Condition, long Tick);

/// <summary>
/// <b>P1d:</b> <paramref name="DebtCents"/> is the household's <c>Debt</c> after the eviction — the moving fee
/// the household's pooled cash could not cover. An eviction is the only thing that ever adds to it, and the
/// shortfall is not a ledger leg (the ledger records what <i>was</i> taken, not what was missing), so this is
/// the only fact that can state it.
/// </summary>
public record TenantEvicted(
    ulong HouseholdId,
    ulong UnitId,
    long ArrearsCents,
    int ArrearsCycles,
    long Tick,
    long? DebtCents = null);

public record TenantNoticeIssued(
    ulong HouseholdId,
    ulong UnitId,
    int Stage,
    long CureDeadlineTick,
    long Tick);

public record HouseholdRelocated(
    ulong HouseholdId,
    ulong FromUnitId,
    ulong ToUnitId,
    long Tick);

public record HouseholdHomeless(ulong HouseholdId, long Tick);

public record HouseholdMoved(
    ulong HouseholdId,
    ulong FromUnitId,
    ulong ToUnitId,
    long DepositCents,
    long FeeCents,
    long Tick);

public record HomePurchased(
    ulong HouseholdId,
    ulong UnitId,
    ulong SellerId,
    long PriceCents,
    long Tick);

public record HomeSold(
    ulong HouseholdId,
    ulong UnitId,
    ulong BuyerId,
    long PriceCents,
    long Tick);

public record ConstructionStarted(
    ulong ProjectId,
    ulong DeveloperId,
    string District,
    string Tier,
    int Units,
    long CostCents,
    int Months,
    long Tick);

public record ConstructionCompleted(
    ulong ProjectId,
    ulong PropertyId,
    int Units,
    long Tick);

public record ConstructionCancelled(ulong ProjectId, string Reason, long Tick);

public record PropertyBuilt(ulong PropertyId, ulong OwnerId, string District, int Units, long Tick);

public record HousingMarketUpdated(
    decimal Index,
    decimal VacancyRate,
    int VacantUnits,
    int TotalUnits,
    long Tick);

public record HouseholdFormed(ulong HouseholdId, ulong HeadId, long Tick);

public record HouseholdMemberJoined(ulong HouseholdId, ulong GenosId, string Role, long Tick);

public record HouseholdMemberLeft(ulong HouseholdId, ulong GenosId, long Tick);

public record HouseholdDissolved(ulong HouseholdId, long Tick);

public record HouseholdHeadChanged(ulong HouseholdId, ulong HeadId, long Tick);

public record PopulationSpawned(
    int Adults,
    int Children,
    int Households,
    int Housed,
    int Sheltered,
    int Homeless,
    long Tick);

public record HousingMigrated(int Households, int Units, long Tick);

public record HousingSnapshotTaken(
    long Tick,
    int Year,
    int Properties,
    int Units,
    int OccupiedUnits,
    int VacantUnits,
    int ShelterBeds,
    int ShelteredHouseholds,
    int HomelessHouseholds,
    int OvercrowdedUnits,
    int UnitsBelowCondition,
    decimal VacancyRate,
    decimal RentIndex,
    long RentRollCents,
    long RentCollectedCents,
    long RentArrearsCents,
    long UtilityArrearsCents,
    long UpkeepPaidCents,
    int EvictionsThisYear,
    int ConstructionUnits,
    decimal MedianRentBurden,
    decimal ShelterOccupancy);
