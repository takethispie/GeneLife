namespace Genelife.Api.Models;

/// <summary>
/// Durable family summary per genos. The live engine is authoritative for the
/// current tick; this document is the rebuildable history.
/// </summary>
public sealed class FamilyDocument
{
    public Guid Id { get; set; }
    public long GenosNetworkId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Age { get; set; }
    public string Stage { get; set; } = string.Empty;
    public string Sex { get; set; } = string.Empty;
    public long PartnerNetworkId { get; set; }
    public long? GuardianNetworkId { get; set; }
    public bool InStateCare { get; set; }
    public bool IsDead { get; set; }
    public HashSet<long> ParentIds { get; set; } = new();
    public HashSet<long> ChildIds { get; set; } = new();
    public HashSet<long> WardIds { get; set; } = new();
    public HashSet<long> TrustIds { get; set; } = new();
    public long InheritanceCents { get; set; }
    public long TrustReleasedCents { get; set; }
    public long UpdatedTick { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// One directed relationship edge (P1f, <c>docs/plans/event-sourced-world-state.md</c> §5). The document
/// already carried everything the <c>Relationship</c> component needs — identity, both endpoints, kind, source
/// and since-tick — and since P1f the loader builds the component from it rather than from the world snapshot.
///
/// <para>
/// <b>What it was missing: nothing.</b> The document already stated every field of the component, and
/// <see cref="EndedTick"/> — written only by <c>relationship_ended</c> — is also the answer to "is this edge still
/// there": it is null exactly when the edge is live. The ambiguity lives in the <i>snapshot</i>, not here: the
/// capture gave a live <c>ExPartner</c> edge a non-null ended tick (its since-tick, which the restore reads back),
/// so a non-null ended tick in the blob means either "live, pairing over" or "removed". The document does not
/// have that problem and does not need a second column to solve it.
/// </para>
/// </summary>
public sealed class RelationshipDocument
{
    public Guid Id { get; set; }
    public long RelationshipNetworkId { get; set; }
    public long FromGenosNetworkId { get; set; }
    public long ToGenosNetworkId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public long SinceTick { get; set; }
    /// <summary>
    /// When the fold saw <c>relationship_ended</c>, and <b>null on every live edge of any kind</b>, including a live
    /// <c>ExPartner</c> one (a pairing's ending is a <c>relationship_formed</c> with the new kind and since-tick, not
    /// an ending of the edge). The loader therefore builds a component exactly for the documents where this is
    /// null — no separate live/ended column is needed, and none is stored.
    /// </summary>
    public long? EndedTick { get; set; }

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// One pregnancy (P1n, <c>docs/plans/event-sourced-world-state.md</c> §5). The document already carried identity, both
/// parents, the dates, the risk, the status, the source, the expected children and three money columns; P1n adds the
/// five columns no fact stated (<see cref="HealthAtConception"/>, <see cref="LastProgressTick"/>,
/// <see cref="Complications"/>, <see cref="CareMonths"/>, <see cref="MissedCareMonths"/>) and folds the care money
/// onto <see cref="CarePaidCents"/> / <see cref="CareArrearsCents"/>, which the projection had never written.
///
/// <para>
/// <b>Two values are deliberately not columns.</b> <c>Status</c> holds what a fact states — <c>Active</c> until it is
/// resolved, then <c>Completed</c> / <c>Lost</c> / <c>Cancelled</c> — and <c>ReadyToBirth</c> is <b>derived at load</b>
/// from <see cref="DueTick"/>, because that is exactly the comparison <c>PregnancySystem</c> makes to set it and
/// <c>BirthSystem</c> makes to birth it (<c>Status is Active or ReadyToBirth &amp;&amp; tick &gt;= DueTick</c>), so no
/// fact moves it and none is needed. <c>ChildrenExpected</c> is one at every creation site and nothing moves it, which
/// is what the loader states rather than a column that would be a constant in disguise.
/// </para>
///
/// <para>
/// <c>LastProgressTick</c> is folded wherever a fact states it (conception, each monthly pass). The month in which a
/// pregnancy became <c>ReadyToBirth</c> advances it without a fact, and that advance is <b>not</b> reconstructed: no
/// code reads the value, and inventing a month for it would be a second answer to a question nothing asks.
/// </para>
/// </summary>
public sealed class PregnancyDocument
{
    public Guid Id { get; set; }
    public long PregnancyNetworkId { get; set; }
    public long CarryingParentNetworkId { get; set; }
    public long OtherParentNetworkId { get; set; }
    public long ConceivedTick { get; set; }
    public long DueTick { get; set; }
    public int RiskBasisPoints { get; set; }
    public string Status { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public int ChildrenExpected { get; set; }
    public long CarePaidCents { get; set; }
    public long CareArrearsCents { get; set; }
    public long ResolvedTick { get; set; }

    // ---- P1n: the five the projection never stated ---------------------------------------------------

    /// <summary>The carrying parent's health when the pregnancy began (<c>pregnancy_started</c>).</summary>
    public int HealthAtConception { get; set; }

    /// <summary>The tick of the last stated progression (<c>pregnancy_started</c>, <c>pregnancy_progressed</c>).</summary>
    public long LastProgressTick { get; set; }

    /// <summary>The complication count the month's care pass applied (<c>pregnancy_progressed</c> after-value).</summary>
    public int Complications { get; set; }

    /// <summary>The number of months of prenatal care charged (<c>pregnancy_progressed</c> after-value).</summary>
    public int CareMonths { get; set; }

    /// <summary>The number of those months whose care went unpaid (<c>pregnancy_progressed</c> after-value).</summary>
    public int MissedCareMonths { get; set; }

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ChildDocument
{
    public Guid Id { get; set; }
    public long ChildNetworkId { get; set; }
    public string Name { get; set; } = string.Empty;
    public long? ParentANetworkId { get; set; }
    public long? ParentBNetworkId { get; set; }
    public long? GuardianNetworkId { get; set; }
    public long HouseholdNetworkId { get; set; }
    public bool InStateCare { get; set; }
    public long BornTick { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class HouseholdCompositionDocument
{
    public Guid Id { get; set; }
    public long HouseholdNetworkId { get; set; }
    public int Members { get; set; }
    public int Children { get; set; }
    public int Dependants { get; set; }
    public string Source { get; set; } = "projection";
    public long UpdatedTick { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// One deceased genos's estate (P1n, <c>docs/plans/event-sourced-world-state.md</c> §5): the settlement summary the
/// document already carried (assets, debts, distributed, escheat, inheritance paid, trusts opened, heirs) <b>plus the
/// queue entry it is waiting in</b>.
///
/// <para>
/// <b>Why the queue entry is here and not a document of its own.</b> The estate queue is a list of
/// <c>EstateRequest</c>s, one per dead genos, and it is <i>not</i> drained in the tick that fills it:
/// <c>DeathProcessingSystem</c> queues at order 576 and <c>EstateSettlementSystem</c> settles at order 580 on a
/// <b>monthly</b> cadence, so a death's estate waits up to a month and a save can catch it waiting. Its key is the
/// deceased genos — the same key this document already has — so a second document would be a second file with the
/// same identity, which is the argument P1f made for the player's social edges.
/// </para>
///
/// <para>
/// <see cref="SettlementPending"/> is what the loader reads: a document with it set contributes one row to the
/// restored <c>EstateQueue</c>, and <c>EstateSettled</c> clears it. Every field of <c>EstateRequest</c> the settlement
/// reads is a column here, from the extended <c>estate_settlement_requested</c>; the arrears are cents here and units
/// in the component, because the fact states cents.
/// </para>
///
/// <para>
/// <b>One stated non-refusal.</b> A settlement abandoned because its genos entity was already destroyed
/// (<c>EstateSettlementSystem</c>'s early return) emits nothing, so its document keeps the request pending; the
/// restore skips a request whose genos is not alive, which is what it did before P1n, and no other reader looks at
/// it. That path is a recovery guard — a death queues its estate a month before its entity is destroyed — and it is
/// recorded here rather than papered over with a fact for a transition that cannot be reached.
/// </para>
/// </summary>
public sealed class EstateDocument
{
    public Guid Id { get; set; }
    public long DeceasedNetworkId { get; set; }
    public long AssetsCents { get; set; }
    public long DebtsCents { get; set; }
    public long DistributedCents { get; set; }
    public long EscheatCents { get; set; }
    public long InheritancePaidCents { get; set; }
    public long TrustsOpenedCents { get; set; }
    public int Heirs { get; set; }
    public long UpdatedTick { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    // ---- P1n: the queue entry, from estate_settlement_requested ---------------------------------------

    /// <summary>True while the estate is waiting in the queue; <c>estate_settled</c> clears it.</summary>
    public bool SettlementPending { get; set; }

    /// <summary>The tick of the death the request is for.</summary>
    public long RequestTick { get; set; }

    public string DeceasedName { get; set; } = string.Empty;
    public int DeceasedAge { get; set; }
    public string Cause { get; set; } = "Other";
    public long HouseholdNetworkId { get; set; }
    public long UnitNetworkId { get; set; }
    public long OwnedUnitNetworkId { get; set; }
    public long HouseholdRentArrearsCents { get; set; }
    public long HouseholdUtilityArrearsCents { get; set; }

    /// <summary>
    /// The heirs the death pass resolved (<c>HeirResolver</c>), by network id. The settlement re-resolves them at
    /// settlement time when the relationship index is available — so this list is the request's own content rather
    /// than the allocation it will make — and it is stated because re-deriving it after the partnerships have ended
    /// would answer a different question.
    /// </summary>
    public List<long> HeirNetworkIds { get; set; } = [];
}

public sealed class FamilyAdminActionDocument
{
    public Guid Id { get; set; }
    public Guid CommandId { get; set; }
    public string Action { get; set; } = string.Empty;
    public string IssuedBy { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public long SubjectA { get; set; }
    public long SubjectB { get; set; }
    public long SubjectC { get; set; }
    public long Tick { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// One minor's trust (P1n, <c>docs/plans/event-sourced-world-state.md</c> §5): a <c>TrustAccount</c> entity, keyed by
/// its own network id — one entity per depositing estate, so a child may hold several.
///
/// <para>
/// <b>The balance is a fold of ledger legs.</b> <c>TrustService</c> is the single writer of <c>TrustAccount.Balance</c>,
/// and it writes a ledger entry for every movement — <c>LedgerKind.TrustDeposit</c> from the estate into the trust at
/// creation, and <c>LedgerKind.TrustRelease</c> out of the trust to the beneficiary or the government on release —
/// with the trust's network id as the leg's party. <c>EconomyContext</c> wires <c>FinanceLedger.Sink</c> to
/// <c>ledger_entry_recorded</c>, so the trust's money is already event-sourced and nothing else can move it: its doc
/// comment says the trust balance "is part of the money supply", and the engineering fact this phase found is that it
/// was already a fold and nobody had said so.
/// </para>
///
/// <para>
/// <b>Two halves, split where the money moves relative to the trust's own existence.</b> The deposit's leg is written
/// <i>before</i> the creation fact, so no document exists to fold it onto; <c>trust_opened</c> therefore states the
/// opening balance, exactly as <c>company_created</c> states a company's seeded capital (P1g). Each release subtracts
/// its own leg. A trust cannot be topped up — the only deposit is the one creation makes — so the two together are
/// exact.
/// </para>
///
/// <para>
/// <b>What the facts were missing:</b> <c>trust_opened</c> did not carry the release age (now it does), and the
/// guardian pointer's replacement after a guardian's death had no fact at all (<c>trust_guardian_reassigned</c> is
/// new). A released trust has no document: <c>TrustService.Close</c> destroys the entity, and the projection deletes
/// the row with <c>trust_released</c>.
/// </para>
/// </summary>
public sealed class TrustDocument
{
    public Guid Id { get; set; }
    public long TrustNetworkId { get; set; }
    public long BeneficiaryNetworkId { get; set; }

    /// <summary>0 when the trust has no guardian — a value the service sets, not a missing row.</summary>
    public long GuardianNetworkId { get; set; }

    /// <summary>The fold of the trust's ledger legs (see the type's note); not a carried balance.</summary>
    public long BalanceCents { get; set; }

    public long CreatedTick { get; set; }
    public long ReleaseAgeTicks { get; set; }
    public long SourceGenosNetworkId { get; set; }
    public long UpdatedTick { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// One child's state-care placement (P1n, <c>docs/plans/event-sourced-world-state.md</c> §5). <c>StateCare</c> is a
/// component <b>of the child genos</b> — <c>GuardianshipService</c> adds it to the minor when nobody can take them and
/// removes it when someone does — so the child's network id is the document's identity and there is no id of its own,
/// exactly the shape <see cref="HouseholdMeterDocument"/> has on its household.
///
/// <para>
/// <b><c>MonthlyCostCents</c> is stated, not a policy read.</b> It is
/// <c>GuardianshipOptions.StateCareMonthlyCost</c> <i>at the moment of the placement</i>, and
/// <c>StateCareSystem</c> bills that per month. Reading the option at load instead would quietly reprice every
/// existing placement the day the setting changed, which neither the world nor the admin surface does: the value is a
/// decision the opening fact already states (<c>state_care_opened</c> carries it), so the column is the fact's value
/// and the derivation would be a different answer.
/// </para>
///
/// <para>
/// A placement that ended has no document: <c>state_care_closed</c> deletes the row, because the component is removed
/// from the child and nothing keeps the closed placement — <c>ChildDocument.InStateCare</c> is the summary document
/// that records the outcome.
/// </para>
/// </summary>
public sealed class StateCareDocument
{
    /// <summary><see cref="DocumentIds.ForNetworkId"/> of the child, because the placement has no id of its own.</summary>
    public Guid Id { get; set; }

    public long ChildNetworkId { get; set; }
    public long SinceTick { get; set; }
    public long MonthlyCostCents { get; set; }
    public long UpdatedTick { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// One family invitation (P1n, <c>docs/plans/event-sourced-world-state.md</c> §5): a <c>FamilyInvitation</c> entity,
/// keyed by the <see cref="Guid"/> the world mints for it and the client answers with — the same identity decision
/// <see cref="SocialRequestDocument"/> made, and for the same reason (an invitation carries its own id and a lifetime
/// it is resolved by, so it is not a list on either genos's document).
///
/// <para>
/// <b><c>PlayerInvited</c> is emitted for two different things</b> — this entity, and the player-keyed
/// <c>PlayerRelationshipInvitation</c> that has no ECS entity at all — so the fact now carries the entity's network id
/// and the fold writes a document only for the non-zero one. Without that split, a player-keyed invitation would have
/// been rebuilt as an entity the world never had.
/// </para>
///
/// <para>
/// <b>Expiry is a read-time comparison, not a column.</b> Nothing ever writes <c>FamilyInvitationStatus.Expired</c> to
/// this component: every reader compares <c>tick &gt; ExpiresTick</c> (the action path, and the pending-invitation
/// lookup). The document therefore folds the three statuses a fact states (<c>Pending</c>, <c>Accepted</c>,
/// <c>Declined</c>) and the loader restores exactly that — writing <c>Expired</c> at load would change behaviour,
/// because one of those lookups tests the status alone.
/// </para>
///
/// <para>
/// <b>An invitation whose party is not in the world is not restored.</b> Invitations are never destroyed, so a
/// dead genos leaves its invitations behind; the load counts them instead of refusing, which is what the restore did
/// before P1n and what the family itself assumes (a reader looks an invitation up by its target entity, and a
/// destroyed entity matches nothing).
/// </para>
/// </summary>
public sealed class FamilyInvitationDocument
{
    public Guid Id { get; set; }

    /// <summary>The entity's network id, so the restored component keeps the identity it had.</summary>
    public long InvitationNetworkId { get; set; }

    public long FromGenosNetworkId { get; set; }
    public long ToGenosNetworkId { get; set; }
    public string Kind { get; set; } = "Partnership";

    /// <summary><c>Pending</c> / <c>Accepted</c> / <c>Declined</c> — the three a fact states; see the type's note.</summary>
    public string Status { get; set; } = "Pending";

    public long CreatedTick { get; set; }
    public long ExpiresTick { get; set; }
    public long UpdatedTick { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
