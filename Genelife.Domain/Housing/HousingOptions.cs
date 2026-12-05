using Genelife.Values;

namespace Genelife.Housing;

/// <summary>
/// Tunable housing policy. Defaults are deliberately conservative so a single
/// bad month does not evict a household and a stable market does not oscillate.
/// </summary>
public sealed class HousingOptions
{
    public decimal AffordabilityRatio { get; set; } = 0.35m;
    public decimal RentBurdenTrigger { get; set; } = 0.40m;
    public decimal TargetVacancyRate { get; set; } = 0.05m;
    public decimal VacancyResponse { get; set; } = 0.50m;
    public decimal MaxIndexStep { get; set; } = 0.05m;
    public decimal MinRentIndex { get; set; } = 0.7m;
    public decimal MaxRentIndex { get; set; } = 1.2m;
    public decimal AnnualRentAdjustmentCap { get; set; } = 0.10m;
    public int MaxEvictionsPerCycle { get; set; } = 5;
    public int NoticeMonths { get; set; } = 1;
    public int MoveCooldownMonths { get; set; } = 3;
    public int OverburdenMonthsBeforeMove { get; set; } = 2;
    public int MaxActiveConstructionProjects { get; set; } = 1;
    public int ConstructionMonths { get; set; } = 6;
    public decimal ConstructionVacancyTrigger { get; set; } = 0.005m;
    public decimal HomelessConstructionTrigger { get; set; } = 0.07m;
    public decimal SeedVacancyRate { get; set; } = 0.01m;

    /// <summary>
    /// The <b>reserved pool</b> of homes kept vacant for player arrivals (GLF-86, PO ruling 2026-12-06):
    /// <c>N</c> units the simulation's own population never bids for, so <i>the Kth player arrival on one
    /// world is granted a home, for K = 1..N</i>.
    ///
    /// <para><b>Not a percentage, and that is the whole point.</b> <see cref="SeedVacancyRate"/> is a
    /// <i>runway</i>: 1.00 % of 1,950 households is exactly 20 spare units, and each arriving life
    /// permanently claimed one, so the margin was gone by arrival #20 (GLF-92's measurement). Doubling the
    /// percentage only moves the wall from #20 to #40. A fixed pool is a promise instead of a runway, and
    /// <see cref="HousingReserve.TopUp"/> refills it as it is used.</para>
    ///
    /// <para>0 disables the reserve. Kept small on purpose: this is a reservation of the town's own
    /// housing stock, not extra capacity, so a large N would be a quiet reallocation of who lives where.</para>
    /// </summary>
    public int PlayerArrivalReserveUnits { get; set; } = 8;
    public Money DefaultPropertyUpkeep { get; set; } = Money.FromUnits(50m);
    public int DefaultDistrictCapacity { get; set; } = 2_000;

    public static HousingOptions Default { get; } = new();

    public HousingOptions Clone() => new()
    {
        AffordabilityRatio = AffordabilityRatio,
        RentBurdenTrigger = RentBurdenTrigger,
        TargetVacancyRate = TargetVacancyRate,
        VacancyResponse = VacancyResponse,
        MaxIndexStep = MaxIndexStep,
        MinRentIndex = MinRentIndex,
        MaxRentIndex = MaxRentIndex,
        AnnualRentAdjustmentCap = AnnualRentAdjustmentCap,
        MaxEvictionsPerCycle = MaxEvictionsPerCycle,
        NoticeMonths = NoticeMonths,
        MoveCooldownMonths = MoveCooldownMonths,
        OverburdenMonthsBeforeMove = OverburdenMonthsBeforeMove,
        MaxActiveConstructionProjects = MaxActiveConstructionProjects,
        ConstructionMonths = ConstructionMonths,
        ConstructionVacancyTrigger = ConstructionVacancyTrigger,
        HomelessConstructionTrigger = HomelessConstructionTrigger,
        SeedVacancyRate = SeedVacancyRate,
        PlayerArrivalReserveUnits = PlayerArrivalReserveUnits,
        DefaultPropertyUpkeep = DefaultPropertyUpkeep,
        DefaultDistrictCapacity = DefaultDistrictCapacity
    };
}
