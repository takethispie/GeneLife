namespace Genelife.Messages.Events;

public sealed record UtilityNetworkStateChanged(
    ulong NetworkId,
    string Service,
    int Production,
    int Capacity,
    int Load,
    int Reserve,
    string FromState,
    string ToState,
    long Tick);

public sealed record UtilityServiceCutOff(
    ulong HouseholdNetworkId,
    string Service,
    string Level,
    string Cause,
    long Tick);

/// <summary>
/// <b>P1e:</b> the household's meter was read — the usage and service levels the monthly consumption pass
/// computed for it. Monthly, from <c>UtilityConsumptionSystem</c>, and the initial reading is emitted when
/// the generator attaches the meter to a new household.
///
/// <para>
/// <b>Why this is a fact and not a derivation.</b> Usage is
/// <c>occupants x per-occupant x level</c>, so a load could recompute it from the member count the household
/// document carries — but the per-occupant figure is an option bag, and the plan's rule is that state the
/// simulation computed is stated by a fact, not recomputed by the loader from a policy it has to keep in
/// step. The reading is one row per household per month, the same cadence as the bill it feeds.
/// </para>
///
/// <para>
/// The meter's <i>money</i> (<c>Arrears</c>, <c>ConsecutivePoorMonths</c>, the cut-off tick) is not here:
/// it moves with the bill, so it is folded from <c>utility_bill_paid</c> / <c>utility_arrears_recorded</c> /
/// <c>utility_service_cut_off</c>, and those facts fire exactly when it changes.
/// </para>
/// </summary>
public sealed record UtilityMeterRead(
    ulong HouseholdNetworkId,
    int WaterUsage,
    int ElectricityUsage,
    string WaterLevel,
    string ElectricityLevel,
    long LastReadingTick,
    long Tick);

public sealed record GroceryPurchase(
    ulong HouseholdNetworkId,
    ulong StoreNetworkId,
    string ItemId,
    int Units,
    long AmountCents,
    long Tick);

public sealed record GrocerySpoiled(
    ulong OwnerNetworkId,
    string ItemId,
    int Units,
    string Reason,
    long Tick);

public sealed record GroceryRestocked(
    ulong StoreNetworkId,
    int Units,
    long CostCents,
    long Tick);

public sealed record UtilityOutageApplied(
    ulong HouseholdNetworkId,
    string WaterLevel,
    string ElectricityLevel,
    float HygieneDelta,
    float EnergyDelta,
    int SpoiledFood,
    long Tick);

public sealed record ConsumptionAdminActionApplied(
    Guid CommandId,
    string Action,
    string IssuedBy,
    string Target,
    string Reason,
    long Tick);

public sealed record ConsumptionMetricsRecorded(
    long Tick,
    int Year,
    int WaterProduction,
    int WaterCapacity,
    int WaterLoad,
    int ElectricityProduction,
    int ElectricityCapacity,
    int ElectricityLoad,
    int Households,
    int CutOffHouseholds,
    int ReducedHouseholds,
    int Stores,
    int StockUnits,
    int SpoiledUnitsThisYear,
    int MalnourishedHouseholds,
    long UtilityRevenueCents,
    long GroceryRevenueCents);

public sealed record NutritionHealthChanged(
    ulong GenosNetworkId,
    int Balance,
    int ConsecutivePoorDays,
    float HealthDelta,
    long Tick);
