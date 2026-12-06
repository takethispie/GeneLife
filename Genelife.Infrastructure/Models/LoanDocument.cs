namespace Genelife.Api.Models;

/// <summary>
/// One company loan's state (P1g, <c>docs/plans/event-sourced-world-state.md</c> §5): the borrower, the principal,
/// the outstanding balance, the rate, the term and the cycles left, the instalment, the state and the missed-payment
/// count.
///
/// <para>
/// <b>Folded from the four loan facts that already existed</b>, with two extensions: <c>loan_issued</c> now states
/// the term (nothing carried it, and a loan that cannot count its cycles pays forever), and
/// <c>loan_payment_made</c> states the cycles remaining after the payment (same reason). Everything else was
/// already exact: the issue states the amount, rate and instalment; the payment states the outstanding balance
/// <b>after</b> it, and the <c>Loan</c> resets its missed-payment count on every payment; the missed and defaulted
/// facts state the count and the state they moved the loan to.
/// </para>
///
/// <para>
/// <b>A loan has an identity worth a stream</b> — <see cref="LoanId"/>, minted by <c>LoanBook</c> and carried by
/// every loan fact — which is why it gets a document of its own rather than a list on the company's. It also
/// outlives the company: a defaulted loan stays on the books after its borrower is gone, and the coverage guard
/// treats a loan whose company document is missing as a refusal only because a loan the world can service must
/// name a company it can reach.
/// </para>
/// </summary>
public sealed class LoanDocument
{
    public Guid Id { get; set; }

    /// <summary><c>Loan.LoanId</c> (<c>loan_issued</c>) — the loan's identity, not a network id.</summary>
    public long LoanId { get; set; }

    /// <summary><c>Loan.CompanyNetworkId</c> (<c>loan_issued</c>), resolved against the company documents at load.</summary>
    public long CompanyNetworkId { get; set; }

    /// <summary><c>Loan.Principal</c> (<c>loan_issued</c>).</summary>
    public long PrincipalCents { get; set; }

    /// <summary><c>Loan.Outstanding</c> — the issue amount, then <c>loan_payment_made</c>'s after-value.</summary>
    public long OutstandingCents { get; set; }

    /// <summary><c>Loan.AnnualRate</c> (<c>loan_issued</c>).</summary>
    public decimal AnnualRate { get; set; }

    /// <summary><c>Loan.TermCycles</c> (<c>loan_issued</c>, extended by P1g).</summary>
    public int TermCycles { get; set; }

    /// <summary><c>Loan.CyclesRemaining</c> — the term at issue, then <c>loan_payment_made</c>'s after-value.</summary>
    public int CyclesRemaining { get; set; }

    /// <summary><c>Loan.PaymentPerCycle</c> (<c>loan_issued</c>).</summary>
    public long PaymentPerCycleCents { get; set; }

    /// <summary>
    /// <c>Loan.State</c> as the enum's name: Active at issue, Repaid when a payment clears the balance, Delinquent
    /// while payments are being missed, Defaulted after the third miss or when the borrower is gone.
    /// </summary>
    public string State { get; set; } = "Active";

    /// <summary><c>Loan.MissedPayments</c> — <c>loan_payment_missed</c>'s after-value; zero after a payment.</summary>
    public int MissedPayments { get; set; }

    /// <summary><c>Loan.IssuedAtTick</c> (<c>loan_issued</c>).</summary>
    public long IssuedAtTick { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
