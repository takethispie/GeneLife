namespace Genelife.Api.Models;

/// <summary>
/// One property's state (P1e, <c>docs/plans/event-sourced-world-state.md</c> §5): its name and district, its
/// owner, the condition the monthly upkeep pass moves, its neighbourhood score, the upkeep it is charged and
/// whether it is a shelter.
///
/// <para>
/// <b>What this document deliberately does not carry.</b> <c>Property.UnitCount</c> is a membership function
/// of the unit documents — the units that name this property are the units it has — and the loader derives
/// it from them, which is the same count <c>HousingRegistry.Rebuild</c> writes into the component.
/// <c>Property.IsShelter</c> is not a column either: every creation site sets it to exactly
/// <c>Tier == HousingTier.Shelter</c>, so the fold derives it from the creation fact's tier.
/// </para>
/// </summary>
public sealed class PropertyDocument
{
    public Guid Id { get; set; }

    /// <summary>The property's network id — the identity its <c>Property</c> component and every reference to it carry.</summary>
    public long NetworkId { get; set; }

    /// <summary><c>Property.Name</c> (<c>property_created</c>, <c>property_updated</c>).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary><c>Property.District</c> (<c>property_created</c>; nothing moves a property between districts).</summary>
    public string District { get; set; } = string.Empty;

    /// <summary>
    /// <c>Property.Owner</c>: 0 means the municipality (<c>Entity.Null</c>), which is how the snapshot's owner
    /// id was read too. Named by <c>property_created</c>; a property's owner does not change at runtime.
    /// </summary>
    public long OwnerNetworkId { get; set; }

    /// <summary><c>Property.Condition</c> — monthly, from <c>maintenance_paid</c> / <c>maintenance_skipped</c>'s after-value, plus an admin repair or edit (<c>property_updated</c>).</summary>
    public float Condition { get; set; }

    /// <summary><c>Property.NeighbourhoodScore</c> (<c>property_created</c>; no later fact changes it).</summary>
    public float NeighbourhoodScore { get; set; }

    /// <summary><c>Property.MonthlyUpkeep</c> (<c>property_created</c>, <c>property_updated</c>).</summary>
    public long MonthlyUpkeepCents { get; set; }

    /// <summary><c>Property.IsShelter</c>, derived: the creation fact's tier is <c>Shelter</c>.</summary>
    public bool IsShelter { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
