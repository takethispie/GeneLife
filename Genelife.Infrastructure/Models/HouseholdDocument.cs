namespace Genelife.Api.Models;

/// <summary>
/// A household's state (P1d, <c>docs/plans/event-sourced-world-state.md</c> §5): identity and head, the
/// tenancy it holds, the rent it is charged and adjusted to, its rent and utility arrears, the eviction-notice
/// ladder, the moving-fee debt, the move counters, and the list of its members.
///
/// <para>
/// <b>One document per household, members embedded.</b> A membership is an edge, not an aggregate: it has no
/// network id of its own, its only key is the pair (household, genos), and every fact about it
/// (<c>household_member_joined</c>, <c>household_member_left</c>, <c>child_born</c>,
/// <c>household_head_changed</c>) is already appended to the <c>household-&lt;networkId&gt;</c> stream. A
/// <c>HouseholdMemberDocument</c> per membership would need an invented identity and a second document per
/// genos to be folded, and it would allow a state the world cannot have — a membership whose household does
/// not exist. Embedded, that state is unrepresentable here, and the guard refuses it where the world
/// snapshot still lists it (see <c>WorldLoadCoverage</c>).
/// </para>
///
/// <para>
/// <b>What this document does not carry.</b> <c>HouseholdMeter</c> and the unit's rent tier belong to the
/// housing-unit family (P1e), and P1e has landed: the meter has its own
/// <see cref="HouseholdMeterDocument"/> — keyed by this household's network id, because the component is
/// attached to the household entity — and the unit's tier and rent are columns of
/// <see cref="HousingUnitDocument"/>. This document still carries <see cref="UtilityArrearsCents"/> and
/// <see cref="NoUtilities"/> because they are the household's own consequence of the utility facts;
/// <c>UtilityConsumptionSystem</c> re-syncs the arrears from the meter every month, as it always did.
/// </para>
/// </summary>
public sealed class HouseholdDocument
{
    public Guid Id { get; set; }

    /// <summary>The household's network id — the identity its <c>Household</c> component and every reference to it carry.</summary>
    public long NetworkId { get; set; }

    /// <summary>The tick <c>household_formed</c> created it. Zero would mean a document no fact created.</summary>
    public long FormedTick { get; set; }

    /// <summary><c>Household.Head</c>: the member the pooled cash is paid from. 0 for a household whose last member left.</summary>
    public long HeadNetworkId { get; set; }

    /// <summary><c>Household.Unit</c>: the unit the tenancy holds. 0 when the household is homeless or empty.</summary>
    public long UnitNetworkId { get; set; }

    /// <summary><c>Household.Tenure</c> as the enum's name (<c>tenancy_started</c>).</summary>
    public string Tenure { get; set; } = "Renter";

    /// <summary><c>Household.MonthlyRent</c> — the lease figure rent is charged from (<c>tenancy_started</c>, <c>household_rent_adjusted</c>).</summary>
    public long MonthlyRentCents { get; set; }

    /// <summary><c>Household.MoveInTick</c> (<c>tenancy_started</c>).</summary>
    public long MoveInTick { get; set; }

    /// <summary><c>Household.ArrearsCycles</c> — "months behind" as the eviction ladder and the UI name it.</summary>
    public int ArrearsCycles { get; set; }

    /// <summary><c>Household.RentArrears</c> (<c>rent_missed</c> / <c>late_fee_applied</c> add, <c>rent_paid</c> and the settling facts state the remainder).</summary>
    public long RentArrearsCents { get; set; }

    /// <summary><c>Household.UtilityArrears</c> (<c>utility_arrears_recorded</c> / <c>utility_bill_paid</c>, P1e's meter afterwards).</summary>
    public long UtilityArrearsCents { get; set; }

    /// <summary><c>Household.Debt</c> — moving fees an eviction's pooled cash could not cover (<c>tenant_evicted</c>).</summary>
    public long DebtCents { get; set; }

    /// <summary><c>Household.LastRentTick</c> — the tick of the last rent posting (<c>rent_paid</c> / <c>rent_missed</c>).</summary>
    public long LastRentTick { get; set; }

    /// <summary><c>Household.LastUtilityTick</c> — the tick of the last utility posting (<c>utility_bill_paid</c> / <c>utility_arrears_recorded</c>).</summary>
    public long LastUtilityTick { get; set; }

    /// <summary><c>Household.NoticeStage</c> — 0 none, 1 warning, 2 late, 3 formal notice with a cure window.</summary>
    public int NoticeStage { get; set; }

    /// <summary><c>Household.NoticeStartedTick</c> (<c>tenant_notice_issued</c>).</summary>
    public long NoticeStartedTick { get; set; }

    /// <summary><c>Household.CureDeadlineTick</c> (<c>tenant_notice_issued</c>; 0 until stage 3 gives one).</summary>
    public long CureDeadlineTick { get; set; }

    /// <summary><c>Household.LastMoveTick</c> — the cooldown marker <c>household_moved</c> sets.</summary>
    public long LastMoveTick { get; set; }

    /// <summary><c>Household.OverburdenMonths</c> (<c>household_overburden_recorded</c>).</summary>
    public int OverburdenMonths { get; set; }

    /// <summary><c>Household.NoUtilities</c> — the meter's service level, folded from the utility facts until P1e owns the meter.</summary>
    public bool NoUtilities { get; set; }

    /// <summary><c>Household.MemberCount</c>, derived: the number of <see cref="Members"/> (the registry counts the same list).</summary>
    public int MemberCount { get; set; }

    /// <summary>The membership edges: deduplicated by genos network id, in the order they joined.</summary>
    public List<HouseholdMemberDocument> Members { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// One membership edge inside <see cref="HouseholdDocument"/>: the <c>HouseholdMember</c> component of a genos
/// — which household it belongs to (the document that holds this entry) and the role it holds there.
/// </summary>
public sealed class HouseholdMemberDocument
{
    public long GenosNetworkId { get; set; }

    /// <summary><c>HouseholdRole</c> as the enum's name.</summary>
    public string Role { get; set; } = string.Empty;

    public long JoinedTick { get; set; }
}
