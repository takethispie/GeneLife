using Genelife.Api.Models;
using Genelife.Enums;
using Genelife.Housing;
using Genelife.Messages.Events;
using Marten;
using Marten.Events.Projections;

namespace Genelife.Api.Projections;

/// <summary>
/// The housing family's structural fold (P1e, <c>docs/plans/event-sourced-world-state.md</c> §5): every fact
/// that creates or changes a <c>Property</c> or a <c>HousingUnit</c>, folded onto
/// <see cref="PropertyDocument"/> and <see cref="HousingUnitDocument"/>. The columns it writes are exactly
/// what <c>WorldRestoreService</c> reads to build those two components without the world snapshot.
///
/// <para>
/// <b>The two cadences this fold exists for.</b> A property's and a unit's <i>condition</i> is the
/// slow-changing value of this family, and neither is a per-tick event:
/// </para>
/// <list type="bullet">
/// <item><b>monthly, from the maintenance pass</b> — <c>maintenance_paid</c> / <c>maintenance_skipped</c>
/// carry the property's condition after the pass (they fire once per property per
/// <c>HousingCostPolicy.ConditionDecayPerMonth</c> cycle), and <c>unit_condition_assessed</c> carries each
/// unit's;</item>
/// <item><b>on the event that changes it</b> — <c>housing_unit_updated</c> and <c>property_updated</c> are
/// the admin edits and already carry after-values, <c>unit_condemned</c> states a condemnation, an eviction's
/// damage arrives as <c>unit_condition_assessed</c>, and <c>home_purchased</c> / <c>home_sold</c> transfer the
/// ownership those two facts name.</item>
/// </list>
/// <para>
/// None of it goes into the 600-tick checkpoint: a monthly condition would be up to 600 ticks stale there
/// while the fact that moved it is exact, and a checkpoint row per unit per 30 s is the write cost the plan
/// rules out (§3.1).
/// </para>
///
/// <para>
/// <b>Update only, never create — except the creation fact.</b> A property document is created by
/// <see cref="Project(PropertyCreated, IDocumentOperations)"/> and a unit document by
/// <see cref="Project(HousingUnitBuilt, IDocumentOperations)"/>; every other handler skips an entity it has
/// no document for, so a fact that arrives for a unit the log never built cannot resurrect one out of a
/// fragment of itself.
/// </para>
/// </summary>
public sealed partial class HousingProjection : EventProjection
{
    // ---- property ------------------------------------------------------------------------------------

    /// <summary>
    /// A property came into being. <c>IsShelter</c> is derived here rather than carried: every creation site
    /// sets <c>Property.IsShelter</c> to exactly <c>Tier == Shelter</c>.
    /// </summary>
    public Task Project(PropertyCreated e, IDocumentOperations ops)
    {
        if (e.PropertyId == 0)
            return Task.CompletedTask;

        ops.Store(new PropertyDocument
        {
            Id = DocumentIds.ForNetworkId(e.PropertyId),
            NetworkId = (long)e.PropertyId,
            Name = e.Name,
            District = e.District,
            OwnerNetworkId = (long)e.OwnerId,
            Condition = e.Condition,
            NeighbourhoodScore = e.Neighbourhood,
            MonthlyUpkeepCents = e.MonthlyUpkeepCents,
            IsShelter = IsShelter(e.Tier),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        return Task.CompletedTask;
    }

    /// <summary>The admin edit: name, condition and upkeep, all carried as after-values by the fact.</summary>
    public Task Project(PropertyUpdated e, IDocumentOperations ops) =>
        UpdateProperty(ops, e.PropertyId, document =>
        {
            if (!string.IsNullOrWhiteSpace(e.Name))
                document.Name = e.Name;

            document.Condition = e.Condition;
            document.MonthlyUpkeepCents = e.UpkeepCents;
        });

    /// <summary>
    /// The monthly upkeep pass, paid: the property's condition after it. This is the fact that makes
    /// <c>ConditionDecayPerMonth</c> a monthly event instead of a per-tick one.
    /// </summary>
    public Task Project(MaintenancePaid e, IDocumentOperations ops) =>
        UpdatePropertyCondition(ops, e.PropertyId, e.Condition);

    /// <summary>The monthly upkeep pass, short: the property decayed at twice the rate and gained nothing.</summary>
    public Task Project(MaintenanceSkipped e, IDocumentOperations ops) =>
        UpdatePropertyCondition(ops, e.PropertyId, e.Condition);

    // ---- unit ----------------------------------------------------------------------------------------

    /// <summary>
    /// A unit came into being, with every value creation gave it — the unit ids <c>property_created</c>'s
    /// count cannot name.
    /// </summary>
    public Task Project(HousingUnitBuilt e, IDocumentOperations ops)
    {
        if (e.UnitId == 0)
            return Task.CompletedTask;

        ops.Store(new HousingUnitDocument
        {
            Id = DocumentIds.ForNetworkId(e.UnitId),
            NetworkId = (long)e.UnitId,
            PropertyNetworkId = (long)e.PropertyId,
            UnitNumber = e.UnitNumber,
            Tier = e.Tier,
            Capacity = e.Capacity,
            BaseRentCents = e.BaseRentCents,
            Condition = e.Condition,
            PurchasePriceCents = e.PurchasePriceCents,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        return Task.CompletedTask;
    }

    /// <summary>
    /// The admin edit of a unit: tier, capacity, rent, condition. Clearing the condemnation when the condition
    /// is back above <c>HousingCostPolicy.UninhabitableThreshold</c> is what <c>HousingRepository.UpdateUnit</c>
    /// does to the entity, so the fold mirrors it; a condition below the threshold does not condemn here,
    /// because neither does the repository — condemnation is the maintenance pass's and an eviction's.
    /// </summary>
    public Task Project(HousingUnitUpdated e, IDocumentOperations ops) =>
        UpdateUnit(ops, e.UnitId, document =>
        {
            document.Tier = e.Tier;
            document.Capacity = e.Capacity;
            document.BaseRentCents = e.BaseRentCents;
            document.Condition = e.Condition;
            if (e.Condition >= HousingCostPolicy.UninhabitableThreshold)
                document.IsCondemned = false;
        });

    /// <summary>One unit's condition and condemnation after the pass, a repair, or an eviction's damage.</summary>
    public Task Project(UnitConditionAssessed e, IDocumentOperations ops) =>
        UpdateUnit(ops, e.UnitId, document =>
        {
            document.Condition = e.Condition;
            document.IsCondemned = e.IsCondemned;
            if (e.PropertyId != 0)
                document.PropertyNetworkId = (long)e.PropertyId;
        });

    /// <summary>A condemnation: the unit is uninhabitable and the maintenance pass removed it from the registry.</summary>
    public Task Project(UnitCondemned e, IDocumentOperations ops) =>
        UpdateUnit(ops, e.UnitId, document =>
        {
            document.Condition = e.Condition;
            document.IsCondemned = true;
        });

    /// <summary>
    /// The arrival reserve was topped up: the units it newly marked. The marker is never removed, so the fact
    /// is a list of additions and nothing has to be folded back out.
    /// </summary>
    public async Task Project(UnitsHeldForArrival e, IDocumentOperations ops)
    {
        foreach (var unitId in e.UnitIds)
        {
            if (unitId == 0)
                continue;

            var document = await ops.LoadAsync<HousingUnitDocument>(DocumentIds.ForNetworkId(unitId));
            if (document is null || document.IsHeldForArrival)
                continue;

            document.IsHeldForArrival = true;
            document.UpdatedAt = DateTimeOffset.UtcNow;
            ops.Store(document);
        }
    }

    /// <summary>
    /// A household bought the unit it lives in: <c>HousingRepository.Purchase</c> transfers the unit to the
    /// buying household, and the buyer is the fact's own household id.
    /// </summary>
    public Task Project(HomePurchased e, IDocumentOperations ops) =>
        UpdateUnit(ops, e.UnitId, document => document.OwnerNetworkId = (long)e.HouseholdId);

    /// <summary>
    /// A household sold the unit: the fact names both sides, and the buyer takes the unit — the same transfer
    /// <c>HousingRepository.Sell</c> makes with <c>HousingRegistry.TransferUnit</c>.
    /// </summary>
    public Task Project(HomeSold e, IDocumentOperations ops) =>
        UpdateUnit(ops, e.UnitId, document => document.OwnerNetworkId = (long)e.BuyerId);

    // ---- helpers -------------------------------------------------------------------------------------

    /// <summary><c>Property.IsShelter</c> is exactly the creation tier, which is why it is not a column.</summary>
    private static bool IsShelter(string tier) =>
        string.Equals(tier, nameof(HousingTier.Shelter), StringComparison.Ordinal);

    private static Task UpdatePropertyCondition(IDocumentOperations ops, ulong propertyId, float? condition) =>
        condition is { } value
            ? UpdateProperty(ops, propertyId, document => document.Condition = value)
            // A fact written before P1e states no after-value; the document keeps what the property's facts
            // have already said rather than gaining a condition nobody stated.
            : Task.CompletedTask;

    private static async Task UpdateProperty(
        IDocumentOperations ops,
        ulong propertyId,
        Action<PropertyDocument> update)
    {
        if (propertyId == 0)
            return;

        var document = await ops.LoadAsync<PropertyDocument>(DocumentIds.ForNetworkId(propertyId));
        if (document is null)
            return;

        update(document);
        document.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(document);
    }

    private static async Task UpdateUnit(
        IDocumentOperations ops,
        ulong unitId,
        Action<HousingUnitDocument> update)
    {
        if (unitId == 0)
            return;

        var document = await ops.LoadAsync<HousingUnitDocument>(DocumentIds.ForNetworkId(unitId));
        if (document is null)
            return;

        update(document);
        document.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(document);
    }
}
