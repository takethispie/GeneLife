namespace Genelife.Messages.Events;

/// <summary>
/// A property entity came into being, with the state it was created in. It is the property document's one
/// creation fact (P1e, <c>docs/plans/event-sourced-world-state.md</c> §5), so every site that creates a
/// <c>Property</c> emits it: <c>HousingBootstrap</c>, the admin repository, and
/// <c>HousingDevelopmentSystem.CompleteProject</c> — which also keeps emitting
/// <see cref="PropertyBuilt"/> for the construction record it already had.
///
/// <para>
/// <b>P1e adds the values creation gives it.</b> <paramref name="OwnerId"/> was 0 on the generator's path
/// (the property had an owner entity but the fact named nobody), and condition, neighbourhood and upkeep
/// were stated nowhere — no later fact changes the last two, so a document could not carry them otherwise.
/// <paramref name="Tier"/> is the property's tier name and is also what <c>Property.IsShelter</c> is
/// derived from: every creation site sets the flag to exactly <c>Tier == Shelter</c>.
/// </para>
/// </summary>
public record PropertyCreated(
    ulong PropertyId,
    ulong OwnerId,
    string Name,
    string District,
    int Units,
    string Tier,
    long Tick,
    float Condition,
    float Neighbourhood,
    long MonthlyUpkeepCents);

public record PropertyUpdated(ulong PropertyId, string Name, float Condition, long UpkeepCents);

/// <summary>
/// <b>P1e:</b> a housing unit came into being, with every value creation gave it. The units of a property
/// are built in a loop and each gets its own network id from the registry, so
/// <see cref="PropertyCreated"/>'s unit <i>count</i> cannot name them: a property states how many units it
/// has, this fact states which ones exist. Emitted by <c>HousingBootstrap</c>, the admin repository and
/// <c>HousingDevelopmentSystem.CompleteProject</c> (the construction-completion path).
///
/// <para>
/// <b>What is deliberately not here:</b> <c>IsVacant</c> and <c>OccupantCount</c>. Both are membership
/// functions of the household facts (<c>tenancy_started</c> / <c>household_relocated</c> /
/// <c>tenant_evicted</c> / <c>household_member_joined</c> / <c>household_member_left</c>) and the loader
/// derives them, which is what <c>HousingRegistry.Rebuild</c> already does to both on every restore.
/// </para>
/// </summary>
public record HousingUnitBuilt(
    ulong UnitId,
    ulong PropertyId,
    string UnitNumber,
    string Tier,
    int Capacity,
    long BaseRentCents,
    float Condition,
    long PurchasePriceCents,
    long Tick);

/// <summary>
/// <b>P1e:</b> a unit's condition (and its condemnation) after the monthly maintenance pass, after an
/// owner-funded repair, and after the damage an eviction leaves. Monthly for the maintenance pass, which is
/// the cadence <c>HousingCostPolicy.ConditionDecayPerMonth</c> assumes.
///
/// <para>
/// <b>Why a fact per unit per month rather than a fold of the maintenance fact.</b> The delta is not one
/// number: <c>MaintenanceSystem</c> moves every unit of a property by <c>+RepairPerMonth * 0.5</c> when the
/// upkeep was paid in full and by <c>-decay * factor</c> when it was not, a repair moves every unit of the
/// property by the same <c>RepairGain</c>, and an eviction moves <i>one</i> unit by <c>-0.05</c> — and a
/// repair is not distinguishable from an admin condition edit in <see cref="PropertyUpdated"/>, which
/// changes no unit at all. Carrying the after-value is the only fold that is exact for all three.
/// </para>
/// </summary>
public record UnitConditionAssessed(
    ulong UnitId,
    ulong PropertyId,
    float Condition,
    bool IsCondemned,
    long Tick);

/// <summary>
/// <b>P1e:</b> the units the arrival reserve (<c>HousingReserve.TopUp</c>) newly marked with
/// <c>HeldForArrival</c>. Emitted at generation, when the pool is created, and again whenever a player's
/// claim leaves the pool one short.
///
/// <para>
/// The marker is never removed, and a marked unit that falls vacant rejoins the pool by itself, so the fact
/// is a list of <i>additions</i> and nothing has to be folded back out. It is one fact for many units
/// because one <c>TopUp</c> pass marks them together and the units belong to different properties; it stays
/// on the <c>world</c> stream for that reason, and the mark itself lives on each unit's document.
/// </para>
/// </summary>
public record UnitsHeldForArrival(IReadOnlyList<ulong> UnitIds, long Tick);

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

/// <summary>
/// The monthly upkeep was paid in full: the paid amount and, since P1e, the property's condition after the
/// pass (<paramref name="Condition"/>). <c>null</c> means the fact predates P1e and states no after-value.
/// The property's condition decays or is repaired by this one fact per month, which is why it carries the
/// after-value instead of a separate monthly condition fact.
/// </summary>
public record MaintenancePaid(
    ulong PropertyId,
    ulong PayerId,
    long AmountCents,
    bool IsMunicipality,
    long Tick,
    float? Condition = null);

/// <summary>
/// The monthly upkeep was short (or nothing) — the property decayed at twice the rate and gained nothing.
/// <paramref name="Condition"/> is the property's condition after the pass (P1e); <c>null</c> predates it.
/// </summary>
public record MaintenanceSkipped(
    ulong PropertyId,
    ulong PayerId,
    long DueCents,
    long PaidCents,
    long Tick,
    float? Condition = null);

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
