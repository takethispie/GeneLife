namespace Genelife.Messages.Events;

public sealed record RelationshipFormed(
    ulong RelationshipId,
    ulong FromGenosId,
    ulong ToGenosId,
    string Kind,
    string Source,
    long Tick);

public sealed record RelationshipEnded(
    ulong RelationshipId,
    ulong FromGenosId,
    ulong ToGenosId,
    string Kind,
    long Tick);

public sealed record PartnershipFormed(ulong GenosAId, ulong GenosBId, int Score, long Tick);

public sealed record PartnershipEnded(ulong GenosAId, ulong GenosBId, string Reason, long Tick);

public sealed record PairingRejected(ulong GenosId, ulong CandidateId, string Reason, long Tick);

public sealed record HouseholdMerged(ulong HouseholdId, ulong IntoHouseholdId, long Tick);

public sealed record HouseholdSplit(ulong HouseholdId, ulong FromHouseholdId, long Tick);

/// <summary>
/// A pregnancy began (P1n). <b>Extended in P1n</b> with the health the carrying parent conceived at
/// (<c>Pregnancy.HealthAtConception</c>): it is read from the parent's <c>Health</c> once, at conception, and no fact
/// restated it, so a reloaded pregnancy came back at 0 — a value the risk model would then re-derive from the wrong
/// starting point.
/// </summary>
public sealed record PregnancyStarted(
    ulong PregnancyNetworkId,
    ulong CarryingParentNetworkId,
    ulong OtherParentNetworkId,
    long ConceivedTick,
    long DueTick,
    long Tick,
    int HealthAtConception = 0);

/// <summary>
/// The month's prenatal-care result for one pregnancy (P1n). <b>Extended in P1n</b> with the after-values of that
/// month's care pass — the money paid and owed, the months counted, the missed ones and the complication count —
/// because <c>PregnancyService.RecordCare</c> is the only writer of all five and it writes them as additions and
/// increments nothing else states. They are stated as <b>after-values</b> rather than as deltas because one fact is
/// emitted per pregnancy per month regardless of which of them moved, and the risk it carries is already the
/// result of all of them (<c>PregnancyRisk.Compute</c> reads the missed months and the complications).
///
/// <para>
/// The fact is now emitted <b>before</b> the month's loss roll, so the final month of a pregnancy that ends in a loss
/// still states the care it was given; <see cref="PregnancyLost"/> then states the resolution.
/// </para>
/// </summary>
public sealed record PregnancyProgressed(
    ulong PregnancyNetworkId,
    int RiskBasisPoints,
    int MonthsRemaining,
    long Tick,
    long CarePaidCents = 0,
    long CareArrearsCents = 0,
    int CareMonths = 0,
    int MissedCareMonths = 0,
    int Complications = 0);

public sealed record PregnancyComplication(
    ulong PregnancyNetworkId,
    string Kind,
    int RiskBasisPoints,
    long Tick);

public sealed record PregnancyLost(
    ulong PregnancyNetworkId,
    string Cause,
    long Tick);

public sealed record PregnancyCancelled(
    ulong PregnancyNetworkId,
    string Reason,
    long Tick);

public sealed record ChildBorn(
    ulong ChildNetworkId,
    ulong ParentANetworkId,
    ulong ParentBNetworkId,
    ulong HouseholdNetworkId,
    long Tick);

/// <summary>
/// A child is born (P1c, <c>docs/plans/event-sourced-world-state.md</c> §5): the birth linkage the loader
/// needs (<see cref="PregnancyNetworkId"/> and <see cref="Tick"/>) plus, since P1c, the traits the newborn
/// was generated with. Those traits are created in <c>NewbornFactory</c> and stated by nothing else, so
/// without them the child's appearance could only come from the world snapshot. <see cref="Traits"/> is
/// optional: a birth recorded before P1c loads with the restore's deterministic migration path.
/// </summary>
public sealed record BirthRecorded(
    ulong ChildNetworkId,
    ulong PregnancyNetworkId,
    string Name,
    long Tick,
    GenosTraits? Traits = null);

public sealed record GuardianshipAssigned(
    ulong ChildNetworkId,
    ulong GuardianNetworkId,
    string Source,
    long Tick);

public sealed record StateCareOpened(
    ulong ChildNetworkId,
    long MonthlyCostCents,
    long Tick);

public sealed record StateCareClosed(
    ulong ChildNetworkId,
    ulong GuardianNetworkId,
    string Reason,
    long Tick);

public sealed record FamilyAdminActionApplied(
    Guid CommandId,
    string Action,
    string IssuedBy,
    string Reason,
    ulong SubjectA,
    ulong SubjectB,
    ulong SubjectC,
    long Tick);

public sealed record ChildCostPaid(
    ulong ChildNetworkId,
    ulong HouseholdNetworkId,
    string Category,
    long AmountCents,
    long Tick);

public sealed record ChildBenefitPaid(
    ulong HouseholdNetworkId,
    int Children,
    long AmountCents,
    long Tick);

public sealed record ConceptionOccurred(
    ulong CarryingParentNetworkId,
    ulong OtherParentNetworkId,
    ulong PregnancyNetworkId,
    long Tick);

/// <summary>
/// An estate opened a minor's trust (P1n). The amount is not the balance: <c>TrustAccount.Balance</c> is a fold of the
/// ledger legs the trust is a party to (the deposit this fact's caller writes, and the releases below), so the fact
/// states who holds it and for how long, and the money folds.
///
/// <para>
/// <b>Extended in P1n</b> with <see cref="ReleaseAgeTicks"/>: it is the age the beneficiary's trust is released at
/// (the estate's <c>InheritanceOptions</c> decision, copied onto the trust at creation) and no fact carried it, so a
/// reloaded trust could not say when it would be released — <c>TrustService.ReleaseDue</c> compares the
/// <i>beneficiary's</i> age against the policy at release time, but the trust's own value is what the release age is
/// recorded as and what the snapshot carried.
/// </para>
/// </summary>
public sealed record TrustOpened(
    ulong TrustNetworkId,
    ulong BeneficiaryNetworkId,
    ulong GuardianNetworkId,
    long AmountCents,
    ulong SourceGenosNetworkId,
    long Tick,
    long ReleaseAgeTicks = 0);

/// <summary>
/// A trust's guardian pointer moved (P1n). <c>TrustService.ReassignAfterGuardianDeath</c> replaces a dead guardian with
/// the beneficiary's currently assigned living adult guardian, or clears it — and nothing stated that transition, so
/// a reloaded trust pointed at a genos who had died. It is a fact of its own rather than an extension of
/// <see cref="TrustOpened"/> because it is not a creation: the trust, its beneficiary, its release age and its money
/// are all already stated, and only this pointer moves. <c>GuardianNetworkId = 0</c> states "no guardian", which is
/// what the service sets when nobody suitable is left — a value, not a missing row.
/// </summary>
public sealed record TrustGuardianReassigned(ulong TrustNetworkId, ulong GuardianNetworkId, long Tick);

public sealed record TrustReleased(
    ulong TrustNetworkId,
    ulong BeneficiaryNetworkId,
    long AmountCents,
    string Reason,
    long Tick);
