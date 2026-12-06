using Genelife.Api.Models;
using Genelife.Messages.Events;
using Marten;
using Marten.Events.Projections;

namespace Genelife.Api.Projections;

/// <summary>
/// The trust fold (P1n, <c>docs/plans/event-sourced-world-state.md</c> §5): one document per <c>TrustAccount</c>
/// entity, keyed by the trust's network id.
///
/// <para>
/// <b>The balance is a fold of ledger legs, not a carried number.</b> <c>TrustService</c> is the only writer of
/// <c>TrustAccount.Balance</c> and it writes a ledger entry for every movement — <c>ledger_entry_recorded</c> for the
/// deposit that funds the trust at creation and for each release out of it — with the trust's network id as the leg's
/// party, so the same fold that counts a company's cash counts a trust's.
/// </para>
///
/// <para>
/// <b>In two halves, split where the money moves relative to the trust's own existence.</b> The deposit's leg is written
/// <i>before</i> the trust's creation fact — <c>TrustService.Create</c> records it and only then emits
/// <c>trust_opened</c> — so no document exists for it to fold onto, and the <b>creation fact states the opening
/// balance</b> it was funded with. That is exactly the call P1g made for a company's seeded capital
/// (<c>company_created</c> states its opening balance for the same reason). Every movement after that is a release, and
/// those fold here: the leg out subtracts. The handler looks at <c>LedgerKind.TrustRelease</c> legs only, so it neither
/// depends on the append order of two different streams nor creates a document for every genos, company and household
/// a leg happens to name.
/// </para>
///
/// <para>
/// <b>What the facts were missing.</b> <c>trust_opened</c> named no release age, so a reloaded trust could not say when
/// it would be released (now it carries it), and the guardian pointer's replacement when a guardian died had <b>no fact
/// at all</b> — <c>TrustService.ReassignAfterGuardianDeath</c> moved it and emitted nothing, so a reloaded trust pointed
/// at a dead genos and the loader would have had to refuse it by name (<c>trust_guardian_reassigned</c> is new). A
/// released trust has no document: <c>trust_released</c> deletes it, because the service destroys the entity and the
/// release leg has already emptied the balance.
/// </para>
/// </summary>
public sealed partial class TrustProjection : EventProjection
{
    public Task Project(TrustOpened e, IDocumentOperations ops) =>
        Update(ops, e.TrustNetworkId, document =>
        {
            document.BeneficiaryNetworkId = (long)e.BeneficiaryNetworkId;
            document.GuardianNetworkId = (long)e.GuardianNetworkId;
            document.CreatedTick = e.Tick;
            document.ReleaseAgeTicks = e.ReleaseAgeTicks;
            document.SourceGenosNetworkId = (long)e.SourceGenosNetworkId;
            // The opening balance: the deposit's ledger leg is written before this fact and has no document to fold
            // onto yet, so the amount the creation states is the trust's balance until something releases it (see the
            // type's note — the same shape company_created's opening balance has).
            document.BalanceCents = e.AmountCents;
            document.UpdatedTick = e.Tick;
        }, create: true);

    public Task Project(TrustGuardianReassigned e, IDocumentOperations ops) =>
        Update(ops, e.TrustNetworkId, document =>
        {
            document.GuardianNetworkId = (long)e.GuardianNetworkId;
            document.UpdatedTick = e.Tick;
        });

    /// <summary>
    /// A trust was released and destroyed. The document goes with it: the beneficiary's wallet has the money
    /// (<c>ledger_entry_recorded</c>), the estate's summary counts it (<c>trust_released</c>), and nothing reads a
    /// released trust.
    /// </summary>
    public async Task Project(TrustReleased e, IDocumentOperations ops)
    {
        var document = await ops.LoadAsync<TrustDocument>(DocumentIds.ForNetworkId(e.TrustNetworkId));
        if (document is not null)
            ops.Delete<TrustDocument>(document.Id);
    }

    /// <summary>
    /// A trust's money moved out: the leg out subtracts, and a trust that has no document (already released) is simply
    /// not found. <c>TrustDeposit</c> legs are skipped — the deposit is written before the trust exists, so
    /// <c>trust_opened</c> states it (see the type's note) — and every other leg kind belongs to another aggregate.
    /// </summary>
    public async Task Project(LedgerEntryRecorded e, IDocumentOperations ops)
    {
        if (e.AmountCents <= 0 || e.FromNetworkId == e.ToNetworkId)
            return;

        if (!string.Equals(e.Kind, nameof(Genelife.Components.Finance.LedgerKind.TrustRelease), StringComparison.Ordinal))
            return;

        if (e.FromNetworkId is { } from)
            await Update(ops, from, document => document.BalanceCents -= e.AmountCents);
    }

    private static async Task Update(
        IDocumentOperations ops,
        ulong trustNetworkId,
        Action<TrustDocument> update,
        bool create = false)
    {
        if (trustNetworkId == 0)
            return;

        var id = DocumentIds.ForNetworkId(trustNetworkId);
        var document = await ops.LoadAsync<TrustDocument>(id);
        if (document is null)
        {
            if (!create)
                return;

            document = new TrustDocument { Id = id, TrustNetworkId = (long)trustNetworkId };
        }

        update(document);
        document.TrustNetworkId = (long)trustNetworkId;
        document.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(document);
    }
}

/// <summary>
/// The state-care fold (P1n, <c>docs/plans/event-sourced-world-state.md</c> §5): one document per child who is in state
/// care, keyed by the child's network id, because <c>StateCare</c> is a component of the child and has no id of its own.
///
/// <para>
/// <b>Two facts state the whole placement</b> and both already existed: <c>state_care_opened</c> carries the monthly
/// cost and the tick the placement started (<c>SinceTick</c>), and <c>state_care_closed</c> ends it — the service removes
/// the component, so the document goes. Nothing needed extending: the placement is (since, cost), and the fact that
/// opens it states both.
/// </para>
/// </summary>
public sealed partial class StateCareProjection : EventProjection
{
    public Task Project(StateCareOpened e, IDocumentOperations ops) =>
        Project(ops, e.ChildNetworkId, document =>
        {
            document.ChildNetworkId = (long)e.ChildNetworkId;
            document.SinceTick = e.Tick;
            document.MonthlyCostCents = e.MonthlyCostCents;
            document.UpdatedTick = e.Tick;
        });

    /// <summary>A placement ended (a guardian was found, or an admin assigned one). The child has no state care, so it
    /// has no document.</summary>
    public async Task Project(StateCareClosed e, IDocumentOperations ops)
    {
        var document = await ops.LoadAsync<StateCareDocument>(DocumentIds.ForNetworkId(e.ChildNetworkId));
        if (document is not null)
            ops.Delete<StateCareDocument>(document.Id);
    }

    private static async Task Project(
        IDocumentOperations ops,
        ulong childNetworkId,
        Action<StateCareDocument> update)
    {
        if (childNetworkId == 0)
            return;

        var id = DocumentIds.ForNetworkId(childNetworkId);
        var document = await ops.LoadAsync<StateCareDocument>(id)
                       ?? new StateCareDocument { Id = id, ChildNetworkId = (long)childNetworkId };

        update(document);
        document.ChildNetworkId = (long)childNetworkId;
        document.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(document);
    }
}

/// <summary>
/// The family-invitation fold (P1n, <c>docs/plans/event-sourced-world-state.md</c> §5): one document per
/// <c>FamilyInvitation</c> entity, keyed by the Guid the world minted for it.
///
/// <para>
/// <b>One fact, two kinds of invitation.</b> <c>player_invited</c> is emitted both for this entity and for the
/// player-keyed <c>PlayerRelationshipInvitation</c>, which has no entity and no network id; the fact now carries the
/// entity's network id (<see cref="PlayerInvited.InvitationNetworkId"/>) and this fold writes a document <b>only</b> when
/// it is non-zero. A response is applied only to a document that exists, which is the same split by another route: a
/// player-keyed invitation's response finds no row here.
/// </para>
///
/// <para>
/// <b>Status folds what a fact states.</b> <c>Pending</c> at creation, <c>Accepted</c> or <c>Declined</c> from the
/// response — and nothing else, because nothing else is written: expiry is the <c>tick &gt; ExpiresTick</c> comparison
/// every reader makes, so the document carries the deadline and not a status derived from it (writing
/// <c>Expired</c> into the component at load would change behaviour — one of the two lookups tests the status alone).
/// </para>
/// </summary>
public sealed partial class FamilyInvitationProjection : EventProjection
{
    public async Task Project(PlayerInvited e, IDocumentOperations ops)
    {
        if (e.InvitationNetworkId == 0 || e.InvitationId == Guid.Empty)
            return;

        var document = await ops.LoadAsync<FamilyInvitationDocument>(e.InvitationId)
                       ?? new FamilyInvitationDocument { Id = e.InvitationId };

        document.InvitationNetworkId = (long)e.InvitationNetworkId;
        document.FromGenosNetworkId = (long)e.FromGenosNetworkId;
        document.ToGenosNetworkId = (long)e.ToGenosNetworkId;
        document.Kind = e.Kind;
        document.CreatedTick = e.Tick;
        document.ExpiresTick = e.ExpiresTick;
        if (string.IsNullOrWhiteSpace(document.Status))
            document.Status = "Pending";
        document.UpdatedTick = e.Tick;
        document.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(document);
    }

    public async Task Project(PlayerInvitationResponded e, IDocumentOperations ops)
    {
        if (e.InvitationId == Guid.Empty)
            return;

        var document = await ops.LoadAsync<FamilyInvitationDocument>(e.InvitationId);
        if (document is null)
            return;

        document.Status = e.Accepted ? "Accepted" : "Declined";
        document.UpdatedTick = e.Tick;
        document.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(document);
    }
}
