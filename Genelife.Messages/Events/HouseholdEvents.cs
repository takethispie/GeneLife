namespace Genelife.Messages.Events;

/// <summary>
/// A tenancy's rent moved to the market (P1d, <c>docs/plans/event-sourced-world-state.md</c> §5):
/// <c>HousingMarketSystem</c> re-prices every renter tenancy at the year boundary, capped by
/// <c>AnnualRentAdjustmentCap</c>, and until this fact existed nothing recorded the result — the lease's
/// <c>MonthlyRent</c> is what rent is charged from, so a restored household paid a rent the world had
/// changed.
///
/// <para>
/// <b>Why no existing event can carry it.</b> <see cref="HousingMarketUpdated"/> states the market index and
/// vacancy, not one household's lease. <see cref="TenancyStarted"/> would be a lie — no tenancy began — and
/// every consumer of it (this fold included) resets the move-in tick, the notice ladder and the arrears on
/// assignment, so re-using it would corrupt the household it describes.
/// </para>
/// </summary>
public record HouseholdRentAdjusted(
    ulong HouseholdId,
    ulong UnitId,
    long PreviousRentCents,
    long MonthlyRentCents,
    long Tick);

/// <summary>
/// The rent-burden counter a household carries from month to month (P1d): <c>Household.OverburdenMonths</c>
/// is incremented while rent exceeds <c>RentBurdenTrigger</c> of household income and reset to zero when it
/// does not, and <c>HousingMoveSystem</c> moves the household once it reaches
/// <c>OverburdenMonthsBeforeMove</c>.
///
/// <para>
/// <b>Why no existing event can carry it.</b> It is a monthly state value, not a transition: no fact states
/// "this household was overburdened this month", <see cref="HousingMarketUpdated"/> states the market rather
/// than a household's burden, and <see cref="HouseholdMoved"/> states the move the counter eventually
/// caused. Emitted whenever the value <b>changes</b>, including back to zero — a stale non-zero count would
/// make a restored household move a month early, which is a move the world did not make.
/// </para>
/// </summary>
public record HouseholdOverburdenRecorded(ulong HouseholdId, int OverburdenMonths, long Tick);

/// <summary>
/// An estate paid part of a household's rent and utility arrears (P1d): <c>EstateSettlementSystem</c>
/// settles the deceased's debts against the household's arrears before the heirs are paid.
///
/// <para>
/// <b>Why no existing event can carry it.</b> <see cref="EstateSettled"/> is genos-scoped and states the
/// settlement totals (assets, debts, distributed, escheat) — not which household's arrears were cleared, nor
/// the rent/utility split the household's two arrears fields need. The arrears are the <b>household's</b>
/// state, so the household-side fact names them; the estate family stays its own phase.
/// </para>
/// </summary>
public record HouseholdArrearsSettled(ulong HouseholdId, long RentCents, long UtilityCents, long Tick);

/// <summary>
/// A member's role inside its household changed (P1d): an adult child who stays at home stops being a
/// <c>Child</c> and becomes a <c>Relative</c> (<c>FamilyHouseholdSystem.ReleaseAdultChildren</c>).
///
/// <para>
/// <b>Why no existing event can carry it.</b> <see cref="HouseholdMemberJoined"/> states a membership with the
/// role it was taken with — emitting it for a role change would tell every reader (and the player's digest)
/// that someone joined a household they were already in. <see cref="HouseholdHeadChanged"/> carries the role
/// implicitly but only for the head edge, which is a different transition (who the household's cash is paid
/// from). The role is a <c>HouseholdMember</c> field, so the fact that changes it says so.
/// </para>
/// </summary>
public record HouseholdMemberRoleChanged(ulong HouseholdId, ulong GenosId, string Role, long Tick);
