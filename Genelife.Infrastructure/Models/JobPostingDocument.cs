namespace Genelife.Api.Models;

/// <summary>
/// One job posting's state (P1g, <c>docs/plans/event-sourced-world-state.md</c> §5): the company and office it
/// belongs to, the position, salary and skill mask, the seat counts and the tick it was posted at.
///
/// <para>
/// <b>Folded from the posting's own facts.</b> <c>job_posting_opened</c> creates the row (identity, company,
/// office, position, salary, requirements, total seats, posted tick); the two seat facts
/// (<c>job_seat_reserved</c> / <c>job_seat_released</c>) move <see cref="OpenSeats"/> by their amount and re-state
/// <see cref="TotalSeats"/> when a resize changed it; <c>job_posting_salary_adjusted</c> (new with P1g — nothing
/// stated a salary change) rewrites the salary; <c>job_posting_closed</c> with <c>Removed</c> deletes the row.
/// </para>
///
/// <para>
/// <b><see cref="OpenSeats"/> is a fold of seat movements, not a carried counter.</b> Every writer of
/// <c>JobPosting.OpenSeats</c> now states its movement — a posting opening, a resize, a hire filling a seat, a
/// resignation re-posting one, a seat held for an arriving player — so the count is the sum of the
/// reservations minus the releases, and the seat entities themselves are derived from it at load (one
/// <c>OpenPosition</c> per open seat, exactly as the restore already created them).
/// </para>
///
/// <para>
/// <b><c>IsClosed</c> is derived on purpose as <c>OpenSeats == 0</c>.</b> The three writers that set the flag set
/// it in the same breath as the count reaching zero, the two are read together at every use site
/// (<c>posting.IsClosed || posting.OpenSeats &lt;= 0</c>), and the one place they can disagree —
/// <c>JobPostingRepository.Resize</c> down to exactly the filled seats, which leaves the flag false with no open
/// seat — is a posting no caller can tell apart from a closed one. So there is no column and no fact for it.
/// </para>
/// </summary>
public sealed class JobPostingDocument
{
    public Guid Id { get; set; }

    /// <summary>The posting's network id (<c>job_posting_opened</c>).</summary>
    public long NetworkId { get; set; }

    /// <summary><c>JobPosting.Company</c> as a network id, resolved against the company documents at load.</summary>
    public long CompanyNetworkId { get; set; }

    /// <summary><c>JobPosting.Office</c> as a network id, resolved against the office documents at load (a missing office refuses).</summary>
    public long OfficeNetworkId { get; set; }

    /// <summary><c>JobPosting.Position</c> (<c>job_posting_opened</c>).</summary>
    public string Position { get; set; } = string.Empty;

    /// <summary><c>JobPosting.SalaryPerCycle</c> (<c>job_posting_opened</c>, <c>job_posting_salary_adjusted</c>).</summary>
    public long SalaryCents { get; set; }

    /// <summary><c>JobPosting.Requirements</c> as the <c>Skill</c> enum's flags (<c>job_posting_opened</c>).</summary>
    public int Requirements { get; set; }

    /// <summary><c>JobPosting.OpenSeats</c> — a fold of <c>job_seat_reserved</c> minus <c>job_seat_released</c>.</summary>
    public int OpenSeats { get; set; }

    /// <summary><c>JobPosting.TotalSeats</c> (<c>job_posting_opened</c>, and the seat facts' after-value on a resize).</summary>
    public int TotalSeats { get; set; }

    /// <summary><c>JobPosting.PostedAtTick</c> (<c>job_posting_opened</c>).</summary>
    public long PostedAtTick { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
