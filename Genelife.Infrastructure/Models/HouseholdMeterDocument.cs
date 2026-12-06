namespace Genelife.Api.Models;

/// <summary>
/// A household's utility meter (P1e, <c>docs/plans/event-sourced-world-state.md</c> §5): the monthly usage
/// the consumption pass reads, the service level it is served at, the arrears the bill leaves, how many
/// months it has been poor, and when it was last cut off.
///
/// <para>
/// <b>Per household, not per unit — and the code decides it, not taste.</b> <c>HouseholdMeter</c> is a
/// component on the <i>household</i> entity: <c>RestoreConsumption</c> adds it to the household, the snapshot
/// keys it by <see cref="HouseholdNetworkId"/> and gives it no network id of its own, and every writer —
/// <c>UtilityConsumptionSystem</c>, <c>UtilityOutageSystem</c>, <c>RentSystem</c> — reaches it through the
/// household it bills. A unit can change hands and a household can move between units; the meter follows the
/// household, because the bill does. So this document's identity <b>is</b> the household's network id and
/// there is no invented id to lose.
/// </para>
///
/// <para>
/// <b>What folds where.</b> The <i>reading</i> is <c>utility_meter_read</c> (monthly). The <i>money</i> is
/// folded from the facts that move it: <c>utility_bill_paid</c> (arrears after the bill, poor-months back to
/// zero) and <c>utility_arrears_recorded</c> (arrears after the bill, poor months + 1), with
/// <c>utility_service_cut_off</c> stating the tick of a cut-off. The document is created by the household's
/// first reading — the generator emits one when it attaches the meter, so a generated world has one per
/// household from tick 0.
/// </para>
///
/// <para>
/// <b>What it deliberately does not carry.</b> Nothing about the <i>city's</i> utility networks: production,
/// capacity, load and state are world-scoped state with no owning entity, they stay in the snapshot, and the
/// service level this document holds is the household's own consequence of them.
/// </para>
/// </summary>
public sealed class HouseholdMeterDocument
{
    /// <summary>The household this meter is attached to. Its identity — a meter has no network id of its own.</summary>
    public long HouseholdNetworkId { get; set; }

    /// <summary><c>HouseholdMeter.WaterUsage</c> (<c>utility_meter_read</c>, monthly).</summary>
    public int WaterUsage { get; set; }

    /// <summary><c>HouseholdMeter.ElectricityUsage</c> (<c>utility_meter_read</c>, monthly).</summary>
    public int ElectricityUsage { get; set; }

    /// <summary><c>HouseholdMeter.WaterLevel</c> as the enum's name (<c>utility_meter_read</c>, <c>utility_service_cut_off</c>).</summary>
    public string WaterLevel { get; set; } = "Full";

    /// <summary><c>HouseholdMeter.ElectricityLevel</c> as the enum's name (<c>utility_meter_read</c>, <c>utility_service_cut_off</c>).</summary>
    public string ElectricityLevel { get; set; } = "Full";

    /// <summary><c>HouseholdMeter.Arrears</c> (<c>utility_bill_paid</c> / <c>utility_arrears_recorded</c> after-value).</summary>
    public long ArrearsCents { get; set; }

    /// <summary><c>HouseholdMeter.LastReadingTick</c> (<c>utility_meter_read</c>).</summary>
    public long LastReadingTick { get; set; }

    /// <summary><c>HouseholdMeter.ConsecutivePoorMonths</c> (+1 per <c>utility_arrears_recorded</c>, 0 per <c>utility_bill_paid</c>).</summary>
    public int ConsecutivePoorMonths { get; set; }

    /// <summary><c>HouseholdMeter.LastCutOffTick</c> (<c>utility_service_cut_off</c> whose level is <c>CutOff</c>).</summary>
    public long LastCutOffTick { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
