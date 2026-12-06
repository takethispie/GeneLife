using Genelife.Api.Models;
using Genelife.Messages.Events;
using Marten;
using Marten.Events.Projections;

namespace Genelife.Api.Projections;

/// <summary>
/// The loan fold (P1g, <c>docs/plans/event-sourced-world-state.md</c> §5): <c>CreditSystem</c>'s four loan facts onto
/// <see cref="LoanDocument"/>, which is what <c>WorldRestoreService</c> reads to build the <c>Loan</c> models the
/// credit system services without the world snapshot.
///
/// <para>
/// <b>Every value is stated, none is re-derived.</b> The issue fact gives the principal, the rate, the term and the
/// instalment, so the document starts from exactly what <c>LoanBook</c> holds; the payment states the outstanding
/// balance <b>after</b> the payment (the interest was accrued onto the balance and then paid out of it, so a fold of
/// the interest and principal legs would have to reproduce that arithmetic) and the cycles remaining, and it resets
/// the missed-payment count the way the system does; the missed fact states how many payments have now been missed and
/// the default fact states the default. The one state the facts imply rather than state is the payment's outcome —
/// <c>Active</c> while a balance is left, <c>Repaid</c> when there is none — which is the same ternary
/// <c>CreditSystem.ServiceLoans</c> assigns.
/// </para>
/// </summary>
public sealed partial class LoanProjection : EventProjection
{
    public Task Project(LoanIssued e, IDocumentOperations ops)
    {
        if (e.LoanId == 0)
            return Task.CompletedTask;

        ops.Store(new LoanDocument
        {
            Id = IdFor(e.LoanId),
            LoanId = (long)e.LoanId,
            CompanyNetworkId = (long)e.CompanyId,
            PrincipalCents = e.AmountCents,
            OutstandingCents = e.AmountCents,
            AnnualRate = e.AnnualRate,
            TermCycles = e.TermCycles,
            CyclesRemaining = e.TermCycles,
            PaymentPerCycleCents = e.PaymentPerCycleCents,
            State = "Active",
            IssuedAtTick = e.Tick,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        return Task.CompletedTask;
    }

    /// <summary>
    /// A payment: the balance and the cycle countdown after it, the cleared missed-payment count, and the state the
    /// system derives from what is left.
    /// </summary>
    public Task Project(LoanPaymentMade e, IDocumentOperations ops) =>
        Update(ops, e.LoanId, document =>
        {
            document.OutstandingCents = e.OutstandingCents;
            document.CyclesRemaining = e.CyclesRemaining;
            document.MissedPayments = 0;
            document.State = e.OutstandingCents > 0 ? "Active" : "Repaid";
        });

    public Task Project(LoanPaymentMissed e, IDocumentOperations ops) =>
        Update(ops, e.LoanId, document =>
        {
            document.MissedPayments = e.MissedPayments;
            document.State = "Delinquent";
        });

    public Task Project(LoanDefaulted e, IDocumentOperations ops) =>
        Update(ops, e.LoanId, document => document.State = "Defaulted");

    /// <summary>
    /// A company was deleted, and its loans were removed from the books with it
    /// (<c>LoanBook.RemoveForCompany</c>) — so their documents go too. A loan left behind would name a company with no
    /// document, which is exactly what the load refuses by name.
    /// </summary>
    public async Task Project(CompanyDeleted e, IDocumentOperations ops)
    {
        if (e.NetworkId == 0)
            return;

        var company = (long)e.NetworkId;
        var loans = await ops.Query<LoanDocument>()
            .Where(document => document.CompanyNetworkId == company)
            .ToListAsync();

        foreach (var loan in loans)
            ops.Delete<LoanDocument>(loan.Id);
    }

    // ---- helpers -------------------------------------------------------------------------------------

    /// <summary>
    /// A loan's document id. <c>LoanId</c> is a <c>ulong</c> counter from <c>LoanBook</c>, not a network id, so it is
    /// widened into the same deterministic id scheme the rest of the documents use.
    /// </summary>
    private static Guid IdFor(ulong loanId) => DocumentIds.ForNetworkId(loanId);

    private static async Task Update(IDocumentOperations ops, ulong loanId, Action<LoanDocument> update)
    {
        if (loanId == 0)
            return;

        var document = await ops.LoadAsync<LoanDocument>(IdFor(loanId));
        if (document is null)
            return;

        update(document);
        document.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(document);
    }
}
