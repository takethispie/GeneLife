namespace Genelife.Api.Models;

/// <summary>
/// One housing unit's state (P1e, <c>docs/plans/event-sourced-world-state.md</c> §5): which property it
/// belongs to, its number, tier, capacity and rent, the condition the maintenance pass moves, the price it
/// would sell for, whether it has been condemned, who owns it after a purchase or sale, and whether it is
/// in the arrival reserve.
///
/// <para>
/// <b>What this document deliberately does not carry.</b> <c>IsVacant</c> and <c>OccupantCount</c> are
/// membership functions of the household facts, not unit state: a unit is vacant exactly when no household's
/// tenancy names it, and its occupant count is that household's member count. The loader derives both from
/// the household documents, which is what <c>HousingRegistry.Rebuild</c> already does to both on every
/// restore (<c>RefreshVacancy</c>, <c>MoveIn</c>) — so a document column would be a second answer to a
/// question the registry owns.
/// </para>
///
/// <para>
/// <b>The <c>Property</c> and <c>Owner</c> references are ids, not entities</b>, and are resolved at load:
/// the property by its <see cref="PropertyNetworkId"/> against the property documents (a unit whose property
/// document is missing is a refusal), the owner by <see cref="OwnerNetworkId"/> against the companies and
/// households, exactly as the snapshot's id did.
/// </para>
/// </summary>
public sealed class HousingUnitDocument
{
    public Guid Id { get; set; }

    /// <summary>The unit's network id — the identity its <c>HousingUnit</c> component and every reference to it carry.</summary>
    public long NetworkId { get; set; }

    /// <summary><c>HousingUnit.Property</c>: the property this unit belongs to (<c>housing_unit_built</c>). 0 would mean a unit no fact sited.</summary>
    public long PropertyNetworkId { get; set; }

    /// <summary><c>HousingUnit.UnitNumber</c> (<c>housing_unit_built</c>).</summary>
    public string UnitNumber { get; set; } = string.Empty;

    /// <summary><c>HousingUnit.Tier</c> as the enum's name (<c>housing_unit_built</c>, <c>housing_unit_updated</c>).</summary>
    public string Tier { get; set; } = "Basic";

    /// <summary><c>HousingUnit.Capacity</c> (<c>housing_unit_built</c>, <c>housing_unit_updated</c>).</summary>
    public int Capacity { get; set; }

    /// <summary><c>HousingUnit.BaseRent</c> (<c>housing_unit_built</c>, <c>housing_unit_updated</c>).</summary>
    public long BaseRentCents { get; set; }

    /// <summary>
    /// <c>HousingUnit.Condition</c> — monthly, from <c>unit_condition_assessed</c> (the maintenance pass, a
    /// repair, an eviction's damage), plus the admin edit <c>housing_unit_updated</c> states.
    /// </summary>
    public float Condition { get; set; }

    /// <summary><c>HousingUnit.PurchasePrice</c> (<c>housing_unit_built</c>).</summary>
    public long PurchasePriceCents { get; set; }

    /// <summary>
    /// <c>HousingUnit.Owner</c>: 0 means none, and the unit's effective owner is its property's
    /// (<c>HousingRegistry.EffectiveOwner</c>). Set by <c>home_purchased</c> / <c>home_sold</c>, which are
    /// the only two things that transfer a unit between owners.
    /// </summary>
    public long OwnerNetworkId { get; set; }

    /// <summary><c>HousingUnit.IsCondemned</c> (<c>unit_condition_assessed</c> / <c>unit_condemned</c>).</summary>
    public bool IsCondemned { get; set; }

    /// <summary>
    /// The <c>HeldForArrival</c> marker (GLF-86): the unit is in the arrival reserve and the simulation's own
    /// population never bids for it. Folded from <c>units_held_for_arrival</c>; never cleared, exactly as the
    /// marker is never removed from the entity.
    /// </summary>
    public bool IsHeldForArrival { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
