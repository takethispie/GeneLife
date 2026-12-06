namespace Genelife.Api.DTOs;

/// <summary>
/// The caller's OWN household, as the M03 household screen reads it: the header, the members, the
/// period's money, the dwelling, the pantry, the lineage record and the continuity rule.
///
/// <para>
/// <b>Facts, never sentences.</b> Every field mirrors one stored fact (or one arithmetic step over stored
/// facts, and says so on the field); every visible word is composed by the client's
/// <c>HouseholdScreenModel</c> (AC-5). There is no preformatted string here, no currency glyph and no
/// percentage text: money is integer cents, time is ticks or in-game years, and states are the
/// simulation's own enum tokens.
/// </para>
///
/// <para>
/// <b>Absence is a value, not a zero.</b> A fact the simulation does not hold is <c>null</c> (or the
/// enclosing section is <c>null</c>), so the client's absence rules render their stated line instead of
/// a plausible <c>0</c>. A member with no seat has no wage, an owned dwelling has no lease figure, and a
/// household without a meter has no water/power split — all three are absent on purpose.
/// </para>
///
/// <para>Every section also carries the read's own four absent facts (rooms, floor area, baskets,
/// days-of-cover) by NOT stating them: see <c>docs/api/household-ledger.md</c>.</para>
/// </summary>
/// <param name="HouseholdNetworkId">The <c>NetworkId</c> of the <c>Household</c> component the caller's live genos belongs to.</param>
/// <param name="AsOfTick">The tick this read was captured at — the freshness stamp (equals <c>WorldDataStatus.Tick</c>).</param>
/// <param name="TicksPerDay">The calendar's day length (<c>SimulationClock.TicksPerDay</c>), so the client converts a tick to a time of day without a second calendar.</param>
/// <param name="Header">The household's identity, dwelling display facts, tenancy, pooled money and counts.</param>
/// <param name="Members">One entry per living member of the household, head first.</param>
/// <param name="Period">The money the simulation posts for the household over the current in-game month.</param>
/// <param name="House">The dwelling's standing facts — capacity, occupation, condition and service levels.</param>
/// <param name="Pantry">The household's shared stock, as the <c>HouseholdPantry</c> component holds it.</param>
/// <param name="Lineage">The family record the relationship index holds for the caller's genos.</param>
/// <param name="Continuity">The estate rule's facts — who play continues as, and the trust release age.</param>
public sealed record HouseholdLedgerStatus(
    ulong HouseholdNetworkId,
    long AsOfTick,
    int TicksPerDay,
    HouseholdLedgerHeader Header,
    IReadOnlyList<HouseholdLedgerMember> Members,
    HouseholdLedgerPeriod Period,
    HouseholdLedgerDwelling House,
    HouseholdLedgerPantry Pantry,
    HouseholdLedgerLineage Lineage,
    HouseholdLedgerContinuity Continuity);

/// <summary>
/// The household's identity and the facts the screen's header line composes from: where the household
/// lives, how long it has been there, what money it holds and who is in it.
/// </summary>
/// <param name="HouseholdNetworkId">The <c>Household</c> entity's <c>NetworkId</c>.</param>
/// <param name="Tenure">The <c>Tenure</c> token — <c>Dependent</c> / <c>Renter</c> / <c>Owner</c> / <c>Sheltered</c>.</param>
/// <param name="PropertyNetworkId">The building's <c>NetworkId</c>; <c>null</c> when the household holds no unit.</param>
/// <param name="UnitNetworkId">The <c>HousingUnit</c>'s <c>NetworkId</c>; <c>null</c> when the household holds no unit.</param>
/// <param name="PropertyName">The building's display name (<c>Property.Name</c>) — the model holds no street address.</param>
/// <param name="District">The building's district (<c>Property.District</c>).</param>
/// <param name="UnitNumber">The unit's own number within the building (<c>HousingUnit.UnitNumber</c>).</param>
/// <param name="Tier">The <c>HousingTier</c> token — <c>Shelter</c> / <c>Basic</c> / <c>Comfortable</c> / <c>Luxury</c>.</param>
/// <param name="TenancyStartTick">The tick the household moved in (<c>Household.MoveInTick</c>); <c>null</c> when it never did.</param>
/// <param name="TenancyAgeDays">The tenancy's age in whole in-game days — <c>(AsOfTick − TenancyStartTick) / TicksPerDay</c>, the same day arithmetic <c>RentSystem</c> and the payslip's <c>PeriodDay</c> use. Absent with <paramref name="TenancyStartTick"/>.</param>
/// <param name="SharedCashCents">The pooled cash the household can spend NOW: <c>HouseholdFinanceService.Cash</c> — the sum of the adult members' <c>Wallet</c> balances, which is what rent and utilities are drawn from. Child wallets are excluded, as the pooling service excludes them.</param>
/// <param name="SharedSavingsCents">The pooled savings <c>HouseholdFinanceService.Savings</c> — the fallback the same service debits when cash does not cover a charge.</param>
/// <param name="RentPerMonthCents">The rent the household is charged per month: the lease figure (<c>Household.MonthlyRent</c>), the shelter fee for a <c>Sheltered</c> household, or <c>0</c> for an owner, a dependent household or one that holds no unit — exactly the figure <c>RentSystem</c> charges from.</param>
/// <param name="RentPerDayCents">The daily posting <c>RentSystem</c> actually makes (GLF-67): <c>RentPerMonthCents / DaysPerMonth</c>, rounded by <c>Money.Multiply</c>.</param>
/// <param name="RentArrearsCents">Rent posted but not paid (<c>Household.RentArrears</c>).</param>
/// <param name="UtilityArrearsCents">Utilities posted but not paid (<c>Household.UtilityArrears</c>).</param>
/// <param name="MemberCount">The household's member count as the housing registry holds it.</param>
/// <param name="WardCount">Members below the work-start age (<c>LifeStagePolicy.WorkStartAge</c>) — the same test <c>HeirResolver</c> uses to hold an inheritance in trust.</param>
/// <param name="EarnerCount">Members holding an <c>Employee</c> seat.</param>
/// <param name="NoUtilities">The <c>Household.NoUtilities</c> flag — the household is in arrears deep enough that the utility service was cut.</param>
public sealed record HouseholdLedgerHeader(
    ulong HouseholdNetworkId,
    string Tenure,
    ulong? PropertyNetworkId,
    ulong? UnitNetworkId,
    string? PropertyName,
    string? District,
    string? UnitNumber,
    string? Tier,
    long? TenancyStartTick,
    int? TenancyAgeDays,
    long SharedCashCents,
    long SharedSavingsCents,
    long RentPerMonthCents,
    long RentPerDayCents,
    long RentArrearsCents,
    long UtilityArrearsCents,
    int MemberCount,
    int WardCount,
    int EarnerCount,
    bool NoUtilities);

/// <summary>
/// One living member of the household: who they are, what they do, what they are paid, how they are, and
/// the next thing the simulation will do that concerns them.
/// </summary>
/// <param name="GenosNetworkId">The genos's <c>NetworkId</c>.</param>
/// <param name="Name">The published name (<c>GenName.Name</c>), never a composed label.</param>
/// <param name="Role">The <c>HouseholdRole</c> token — <c>Head</c> / <c>Partner</c> / <c>Child</c> / <c>Relative</c> / <c>Other</c>.</param>
/// <param name="Age">The genos's integer age (<c>Alive.Age</c>).</param>
/// <param name="JobTitle">The seat's title (<c>Employee.Position</c>); <c>null</c> for a member with no seat — the absence the screen renders as "no income", never as a zero wage.</param>
/// <param name="WagePerDayCents">The wage ONE attended shift posts: <c>SalaryPerCycle / DaysPerPayCycle</c>, the same divisor <c>PayrollSystem.PayShift</c> uses (GLF-67). Absent with <paramref name="JobTitle"/>.</param>
/// <param name="WagePerCycleCents">The contracted gross per pay cycle (<c>Employee.SalaryPerCycle</c>). Absent with <paramref name="JobTitle"/>.</param>
/// <param name="HealthValue">The member's long-term condition, 0–100 (<c>Health.Value</c>). A continuous value, not a word: the model has no mood and no condition token.</param>
/// <param name="NextEventCode">The next thing the simulation will do for this member, in the schedule vocabulary the day ribbon already uses: <c>action:&lt;type&gt;</c> for the action span in flight, else <c>payday</c> for an earner or <c>rent_due</c> for anyone else. <c>null</c> when nothing is scheduled.</param>
/// <param name="NextEventTick">The tick that event lands on — the open span's declared end, or the clock's next pay-cycle / month boundary. Absent with <paramref name="NextEventCode"/>.</param>
public sealed record HouseholdLedgerMember(
    ulong GenosNetworkId,
    string Name,
    string Role,
    int Age,
    string? JobTitle,
    long? WagePerDayCents,
    long? WagePerCycleCents,
    float? HealthValue,
    string? NextEventCode,
    long? NextEventTick);

/// <summary>
/// The period's money. <b>A month is the period</b>: utilities are a monthly meter read and consumer
/// spending is a monthly pass, and rent and wages are the same figures posted in daily slices (GLF-67).
/// Every line is integer cents and <see cref="NetCents"/> is exactly
/// <c>WagesIn − Rent − UtilitiesDue − Consumption</c>.
/// </summary>
/// <param name="PeriodKind">The period the figures below are stated over — always <c>month</c>, the calendar the simulation's monthly passes and meter reads share. Not a guess and not a week: the simulation has no week.</param>
/// <param name="PeriodNumber">The in-game month index, 1-based (<c>tick / TicksPerMonth + 1</c>).</param>
/// <param name="DaysPerMonth">The calendar's month length (<c>SimulationClock.DaysPerMonth</c>).</param>
/// <param name="WagesInCents">The wages this household's earners are paid per month: the sum over members holding a seat of <c>SalaryPerCycle / monthsPerPayCycle</c>, the same conversion <c>HouseholdFinanceService.MonthlyIncome</c> makes.</param>
/// <param name="EarnerCount">The members whose wage the line above counts.</param>
/// <param name="RentCents">The month's rent — the same figure as <c>Header.RentPerMonthCents</c>, stated here so the period reconciles without reading another section.</param>
/// <param name="UtilitiesDueCents">The month's utility bill net of the subsidy, computed exactly as <c>RentSystem</c> computes it at a month boundary.</param>
/// <param name="UtilitiesWaterCents">The water half of the bill — <c>UtilityTariff.WaterBill(meter.WaterUsage)</c>. <c>null</c> for a household with no meter, where the bill is a tier estimate and has no water/power split.</param>
/// <param name="UtilitiesPowerCents">The power half — <c>UtilityTariff.ElectricityBill(meter.ElectricityUsage)</c>; absent with <paramref name="UtilitiesWaterCents"/>.</param>
/// <param name="UtilitiesSubsidyCents">The subsidy the provider absorbs (<c>UtilityOptions.SubsidyBasisPoints</c> of the full bill) — the difference between the meter tariff and <paramref name="UtilitiesDueCents"/>.</param>
/// <param name="ConsumptionCents">What the members spent in the month's consumer pass: the sum of <c>ConsumptionState.LastCycleSpent</c>. It is the whole consumer basket — the component does not keep a food/groceries split.</param>
/// <param name="ConsumptionUnmetCents">Demand that pass could not fund: the sum of <c>ConsumptionState.UnmetDemand</c>.</param>
/// <param name="NetCents">The period total: wages in minus rent, utilities and consumption. It is the arithmetic of the four lines above and nothing else.</param>
/// <param name="NextPaydayTick">The clock's next pay-cycle boundary (<c>SimulationClock.NextPayCycleBoundary</c>) — a recurring window the payroll reads, not a prediction.</param>
/// <param name="NextRentDueTick">The clock's next month boundary (<c>SimulationClock.NextMonthBoundary</c>), when the utility bill posts; rent itself posts daily.</param>
public sealed record HouseholdLedgerPeriod(
    string PeriodKind,
    int PeriodNumber,
    int DaysPerMonth,
    long WagesInCents,
    int EarnerCount,
    long RentCents,
    long UtilitiesDueCents,
    long? UtilitiesWaterCents,
    long? UtilitiesPowerCents,
    long UtilitiesSubsidyCents,
    long ConsumptionCents,
    long ConsumptionUnmetCents,
    long NetCents,
    long NextPaydayTick,
    long NextRentDueTick);

/// <summary>
/// The dwelling: the simulation's standing facts about the unit the household occupies. Rooms and floor
/// area are not among them — the model has a capacity and an occupant count, not a plan.
/// </summary>
/// <param name="UnitNetworkId">The <c>HousingUnit</c>'s <c>NetworkId</c>; <c>null</c> when the household holds no unit (it is homeless or sheltered elsewhere).</param>
/// <param name="PropertyNetworkId">The building's <c>NetworkId</c>.</param>
/// <param name="Tier">The <c>HousingTier</c> token.</param>
/// <param name="UnitNumber">The unit's number within the building (<c>HousingUnit.UnitNumber</c>).</param>
/// <param name="Capacity">How many occupants the unit is built for (<c>HousingUnit.Capacity</c>).</param>
/// <param name="OccupantCount">How many it holds now (<c>HousingUnit.OccupantCount</c>, the cached count the registry maintains).</param>
/// <param name="Overcrowded"><c>OccupantCount &gt; Capacity</c> — the same predicate as <c>HousingUnit.IsOvercrowded</c>.</param>
/// <param name="IsCondemned">The unit was condemned by the housing pass (<c>HousingUnit.IsCondemned</c>).</param>
/// <param name="Condition">The unit's condition, 0–1 (<c>HousingUnit.Condition</c>). A continuous value: the model has no condition token.</param>
/// <param name="PropertyCondition">The building's condition, 0–1 (<c>Property.Condition</c>).</param>
/// <param name="Metered">True when the household carries a <c>HouseholdMeter</c> — the read that makes a water/power split available.</param>
/// <param name="WaterService">The <c>ServiceLevel</c> token for water — <c>Full</c> / <c>Reduced</c> / <c>CutOff</c>; absent with <paramref name="Metered"/>.</param>
/// <param name="ElectricityService">The <c>ServiceLevel</c> token for electricity; absent with <paramref name="Metered"/>.</param>
/// <param name="UtilitiesArrearsCents">The meter's own arrears figure (<c>HouseholdMeter.Arrears</c>), the read the cut-off ladder uses; <c>0</c> without a meter.</param>
/// <param name="NoUtilities">The <c>Household.NoUtilities</c> flag — service was cut, whatever the meter's level says.</param>
public sealed record HouseholdLedgerDwelling(
    ulong? UnitNetworkId,
    ulong? PropertyNetworkId,
    string? Tier,
    string? UnitNumber,
    int Capacity,
    int OccupantCount,
    bool Overcrowded,
    bool IsCondemned,
    float? Condition,
    float? PropertyCondition,
    bool Metered,
    string? WaterService,
    string? ElectricityService,
    long UtilitiesArrearsCents,
    bool NoUtilities);

/// <summary>
/// The household's shared stock, straight off the <c>HouseholdPantry</c> component. The component holds
/// two unit counts — food and household goods — and no per-item lines; there is no basket concept in the
/// simulation, so there is no basket count and no days-of-cover here.
/// </summary>
/// <param name="HasPantry">True when the household carries a <c>HouseholdPantry</c> at all; an empty pantry and an absent one are different states.</param>
/// <param name="FoodUnits">The stock of food units (<c>HouseholdPantry.FoodUnits</c>) — what a member's Eat action consumes.</param>
/// <param name="HouseholdGoods">The stock of household goods (<c>HouseholdPantry.HouseholdGoods</c>) — what a shower consumes.</param>
/// <param name="LastPurchaseTick">The tick the pantry was last bought into (<c>HouseholdPantry.LastPurchaseTick</c>); <c>null</c> when it never was.</param>
public sealed record HouseholdLedgerPantry(
    bool HasPantry,
    int FoodUnits,
    int HouseholdGoods,
    long? LastPurchaseTick);

/// <summary>
/// The family record the relationship index holds for the caller's genos: how many people it knows, how
/// many generations it spans, and one node per known person.
///
/// <para>
/// <b>The counts are the RECORD's, never the drawn tree's</b> (owner ruling, item 38 §2):
/// <see cref="GenerationCount"/> and <see cref="KnownCount"/> state what the record holds, and the client
/// passes them through verbatim even when it draws fewer nodes.
/// </para>
/// </summary>
/// <param name="GenerationCount">How many generations the record spans — the distinct ancestor levels, the player's own level and the distinct descendant levels it holds a node for.</param>
/// <param name="KnownCount">How many distinct people the record knows: the player, the ancestors and descendants the parent/child edges reach, the siblings, the partners and ex-partners, and the guardians and wards.</param>
/// <param name="Nodes">One entry per known person, the player's own node included.</param>
public sealed record HouseholdLedgerLineage(
    int GenerationCount,
    int KnownCount,
    IReadOnlyList<HouseholdLedgerLineageNode> Nodes);

/// <summary>
/// One person the family record knows, with the relation and generation the record places them at.
/// </summary>
/// <param name="GenosNetworkId">The genos's <c>NetworkId</c>.</param>
/// <param name="Name">The published name (<c>GenName.Name</c>).</param>
/// <param name="Generation">The level the record places this person at, relative to the player: <c>0</c> for the player, its siblings and its partners, negative for ancestors, positive for descendants. <c>null</c> for a guardian or ward, whose edge is a care relation and states no generation.</param>
/// <param name="Relation">The relation token: <c>self</c> / <c>parent</c> / <c>child</c> / <c>sibling</c> / <c>partner</c> / <c>ex-partner</c> / <c>guardian</c> / <c>ward</c>.</param>
/// <param name="IsPlayer">True on the caller's own node only.</param>
/// <param name="BirthYear">The in-game year of birth — <c>YearOf(AsOfTick − AgeTicks)</c>, arithmetic over the stored age, so it never drifts from the age it is derived from.</param>
/// <param name="Age">The integer age (<c>Alive.Age</c>).</param>
/// <param name="DeathTick">The tick a dead node died (<c>Dead.Tick</c>). Absent for a living node. <b>Rarely present</b>: the engine destroys a dead genos a month after death, so a long-dead ancestor is not in the live record at all — see the doc's gaps.</param>
/// <param name="DeathYear">The in-game year of the death tick (<c>SimulationClock.YearOf</c>); absent with <paramref name="DeathTick"/>.</param>
/// <param name="DeathCause">The <c>DeathCause</c> token (<c>Age</c> / <c>Illness</c> / <c>Starvation</c> / <c>Exposure</c> / <c>Other</c>); absent with <paramref name="DeathTick"/>.</param>
/// <param name="Partnerships">This person's partner and ex-partner edges, the material the join line is composed from.</param>
public sealed record HouseholdLedgerLineageNode(
    ulong GenosNetworkId,
    string Name,
    int? Generation,
    string Relation,
    bool IsPlayer,
    int? BirthYear,
    int Age,
    long? DeathTick,
    int? DeathYear,
    string? DeathCause,
    IReadOnlyList<HouseholdLedgerPartnership> Partnerships);

/// <summary>
/// One partnership edge of a lineage node: who, since when, and — when the pairing has ended — the year
/// it ended and the year the partner died. "Widowed" and "remarried" are the CLIENT's words for these
/// three facts; the server states none of them.
/// </summary>
/// <param name="PartnerGenosId">The partner's <c>NetworkId</c>.</param>
/// <param name="PartnerName">The partner's published name.</param>
/// <param name="SinceYear">The in-game year the pairing began (<c>Relationship.SinceTick</c>) on a LIVE partner edge; <c>null</c> on an ended one, because <c>RelationshipService</c> overwrites the edge's since-tick with the tick it ends and the begin year is then no longer held — see the doc's gaps.</param>
/// <param name="EndedYear">The in-game year the pairing ended, read from the <c>ExPartner</c> edge's own since-tick; absent while the pairing is live.</param>
/// <param name="PartnerDiedYear">The in-game year the partner died (<c>Dead.Tick</c>) — the fact behind "widowed"; absent while the partner is alive or already destroyed.</param>
public sealed record HouseholdLedgerPartnership(
    ulong PartnerGenosId,
    string PartnerName,
    int? SinceYear,
    int? EndedYear,
    int? PartnerDiedYear);

/// <summary>
/// The estate/continuity rule's FIELDS (owner ruling, Memanto <c>219e24bd</c>): heir, alternate and the
/// trust release age. The client composes the continuation sentence from them; the server publishes no
/// sentence and no share text.
/// </summary>
/// <param name="HeirGenosId">The first allocation of <c>HeirResolver.Resolve</c> — the tier the record would continue as (partner, then children, then the upward tiers), resolved on the live relationship index.</param>
/// <param name="AlternateGenosId">The second allocation of the same plan; <c>null</c> when the plan names only one heir.</param>
/// <param name="TrustReleaseAgeYears">The age a minor's inheritance is held in trust until — <c>LifeStagePolicy.WorkStartAge</c>, the same value <c>EstateSettlementSystem</c> converts to <c>ReleaseAgeTicks</c>.</param>
public sealed record HouseholdLedgerContinuity(
    ulong? HeirGenosId,
    ulong? AlternateGenosId,
    int TrustReleaseAgeYears);
