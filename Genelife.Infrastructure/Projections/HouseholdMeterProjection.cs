using Genelife.Api.Models;
using Genelife.Components.Consumption;
using Genelife.Messages.Events;
using Marten;
using Marten.Events.Projections;

namespace Genelife.Api.Projections;

/// <summary>
/// The meter's fold (P1e, <c>docs/plans/event-sourced-world-state.md</c> §5) onto
/// <see cref="HouseholdMeterDocument"/>, keyed by the household it is attached to.
///
/// <para>
/// <b>The cadence.</b> A meter's usage is read monthly by <c>UtilityConsumptionSystem</c> — the same pass that
/// emits <c>utility_service_cut_off</c> when a level changes — so the reading is one
/// <c>utility_meter_read</c> per household per month, not a per-tick sample. Its <i>money</i> moves with the
/// bill (<c>utility_bill_paid</c> / <c>utility_arrears_recorded</c>, monthly) and with a cut-off, so no counter
/// here is ever derived from a per-tick value.
/// </para>
///
/// <para>
/// <b>Update only, never create — except the first reading.</b> The document is created by
/// <c>utility_meter_read</c>, which the generator emits when it attaches the meter to a household, so a
/// generated world has one document per household from the first tick. A household formed later gets its
/// document at its first monthly reading; until then the world has a fresh meter, and the restore gives it
/// one (<c>RestoreConsumption</c>'s existing bootstrap), which is the same state.
/// </para>
///
/// <para>
/// <b>Deleted with the household.</b> A dissolved household's meter goes when the entity does, so this fold
/// deletes the document on <c>household_dissolved</c>. That is what makes the loader's rule sound: a meter
/// document always names a living household, and one that names no household document is a refusal.
/// </para>
/// </summary>
public sealed partial class HouseholdMeterProjection : EventProjection
{
    /// <summary>A reading: what the monthly consumption pass measured and the level it served it at.</summary>
    public async Task Project(UtilityMeterRead e, IDocumentOperations ops)
    {
        if (e.HouseholdNetworkId == 0)
            return;

        // The identity IS the household's network id: a meter has no id of its own (see the document).
        var document = await ops.LoadAsync<HouseholdMeterDocument>((long)e.HouseholdNetworkId);
        if (document is null)
        {
            ops.Store(new HouseholdMeterDocument
            {
                HouseholdNetworkId = (long)e.HouseholdNetworkId,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                WaterUsage = e.WaterUsage,
                ElectricityUsage = e.ElectricityUsage,
                WaterLevel = e.WaterLevel,
                ElectricityLevel = e.ElectricityLevel,
                LastReadingTick = e.LastReadingTick
            });
            return;
        }

        document.WaterUsage = e.WaterUsage;
        document.ElectricityUsage = e.ElectricityUsage;
        document.WaterLevel = e.WaterLevel;
        document.ElectricityLevel = e.ElectricityLevel;
        document.LastReadingTick = e.LastReadingTick;
        document.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(document);
    }

    /// <summary>
    /// A bill was paid: the arrears the posting left, and the poor-months counter back to zero — exactly the
    /// two writes <c>RentSystem</c> makes to the meter when the bill is covered.
    /// </summary>
    public Task Project(UtilityBillPaid e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document =>
        {
            document.ConsecutivePoorMonths = 0;
            if (e.ArrearsCents is { } arrears)
                document.ArrearsCents = arrears;
        });

    /// <summary>
    /// A bill went unpaid: the arrears after the posting, and one more poor month — <c>RentSystem</c>
    /// increments the counter on the entity too.
    /// </summary>
    public Task Project(UtilityArrearsRecorded e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdId, document =>
        {
            document.ArrearsCents = e.ArrearsCents;
            document.ConsecutivePoorMonths += 1;
        });

    /// <summary>
    /// The service level changed: a level of <c>CutOff</c> is the cut-off the meter dates. The fact names one
    /// service, so only that service's level moves here; a restored level is a level, not a cut-off, and
    /// leaves the date alone — which is what the entity's single <c>LastCutOffTick</c> field records.
    /// </summary>
    public Task Project(UtilityServiceCutOff e, IDocumentOperations ops) =>
        Update(ops, e.HouseholdNetworkId, document =>
        {
            if (string.Equals(e.Service, nameof(UtilityService.Water), StringComparison.Ordinal))
                document.WaterLevel = e.Level;
            else if (string.Equals(e.Service, nameof(UtilityService.Electricity), StringComparison.Ordinal))
                document.ElectricityLevel = e.Level;

            if (string.Equals(e.Level, nameof(ServiceLevel.CutOff), StringComparison.Ordinal))
                document.LastCutOffTick = e.Tick;
        });

    /// <summary>The household is gone, so its meter is gone: the entity it was a component of no longer exists.</summary>
    public async Task Project(HouseholdDissolved e, IDocumentOperations ops)
    {
        var id = (long)e.HouseholdId;
        var document = await ops.LoadAsync<HouseholdMeterDocument>(id);
        if (document is not null)
            ops.Delete<HouseholdMeterDocument>(id);
    }

    private static async Task Update(
        IDocumentOperations ops,
        ulong householdNetworkId,
        Action<HouseholdMeterDocument> update)
    {
        if (householdNetworkId == 0)
            return;

        var document = await ops.LoadAsync<HouseholdMeterDocument>((long)householdNetworkId);
        if (document is null)
            return;

        update(document);
        document.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(document);
    }
}
