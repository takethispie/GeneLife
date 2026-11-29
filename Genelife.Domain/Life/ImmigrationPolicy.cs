using Genelife.Values;

namespace Genelife.Life;

/// <summary>
/// Population inflow policy. Inflow is disabled until a non-zero target is set,
/// so existing worlds do not start spawning immigrants unexpectedly.
/// </summary>
public sealed class ImmigrationPolicy
{
    public int TargetPopulation { get; set; }
    public bool Enabled { get; set; } = true;
    public decimal MinimumWorkingAgeShare { get; set; } = 0.55m;
    public decimal UnemploymentPauseThreshold { get; set; } = 0.10m;
    public Money ImmigrantStartingCash { get; set; } = Money.FromUnits(500m);
    public decimal AnnualArrivalShare { get; set; } = 0.02m;
    public int MinimumAnnualArrivals { get; set; } = 5;
    public int PendingExpiryMonths { get; set; } = 12;
    public int MinArrivalAge { get; set; } = 18;
    public int MaxArrivalAge { get; set; } = 45;

    /// <summary>
    /// Continuity backstop, absolute count. When the living population falls
    /// below this count, immigration may resume even while the unemployment
    /// pause is set — the labour-market pause is a signal, not a reason to let
    /// the town die out. 0 (the default) derives the floor from
    /// <see cref="ContinuityFloorShare"/>. This is a backstop, not a target band.
    /// </summary>
    public int ContinuityFloor { get; set; }

    /// <summary>
    /// Default continuity floor as a fraction of the seeded
    /// <see cref="TargetPopulation"/>, used when <see cref="ContinuityFloor"/>
    /// is 0. A quarter of the seeded target is unambiguously below it, so the
    /// backstop can never act as a target band. 0 disables the backstop.
    /// </summary>
    public decimal ContinuityFloorShare { get; set; } = 0.25m;

    public static ImmigrationPolicy Default { get; } = new();

    /// <summary>
    /// Resolved continuity floor for the current <see cref="TargetPopulation"/>:
    /// the explicit <see cref="ContinuityFloor"/> when set, otherwise the
    /// <see cref="ContinuityFloorShare"/> of the seeded target. Returns 0 when
    /// the backstop is disabled.
    /// </summary>
    public int EffectiveContinuityFloor() =>
        ContinuityFloor > 0
            ? ContinuityFloor
            : (int)(TargetPopulation * ContinuityFloorShare);

    public ImmigrationPolicy Clone() => new()
    {
        TargetPopulation = TargetPopulation,
        Enabled = Enabled,
        MinimumWorkingAgeShare = MinimumWorkingAgeShare,
        UnemploymentPauseThreshold = UnemploymentPauseThreshold,
        ImmigrantStartingCash = ImmigrantStartingCash,
        AnnualArrivalShare = AnnualArrivalShare,
        MinimumAnnualArrivals = MinimumAnnualArrivals,
        PendingExpiryMonths = PendingExpiryMonths,
        MinArrivalAge = MinArrivalAge,
        MaxArrivalAge = MaxArrivalAge,
        ContinuityFloor = ContinuityFloor,
        ContinuityFloorShare = ContinuityFloorShare
    };

    public int AnnualBudget(int currentPopulation)
    {
        if (currentPopulation <= 0)
            return 0;
        var share = (int)Math.Ceiling(currentPopulation * AnnualArrivalShare);
        return Math.Max(MinimumAnnualArrivals, share);
    }
}
