namespace Genelife.Api.Models;

/// <summary>
/// One office's state (P1g, <c>docs/plans/event-sourced-world-state.md</c> §5): which company it belongs to, its
/// name, capacity and recurring operating cost, and whether it has been closed.
///
/// <para>
/// <b>Folded from the three facts that already existed and were already emitted</b> —
/// <c>office_created</c>, <c>office_updated</c> and <c>office_closed</c> — with two gaps closed: the
/// headquarters <c>CompanyRepository.Add</c> creates for a generated company never emitted its creation, and
/// the solvency path's "close one empty office" and the liquidation path's office closure emitted nothing. Both
/// now emit the facts the document folds.
/// </para>
///
/// <para>
/// <b><c>SeatsUsed</c> is deliberately not a column.</b> The component's seat count is
/// <c>OfficeSeatAccounting.UsedSeats</c> = the employees in the office + the open seats of its postings, and both
/// halves load from documents (<c>GenosDocument.Employee.OfficeNetworkId</c> and
/// <c>JobPostingDocument.OpenSeats</c>), so the loader derives it exactly as <c>RefreshUsedSeats</c> derives it on
/// every tick that moves a seat. A column would be a second answer to a question the seat accounting already
/// owns — the same reason P1e left a unit's <c>OccupantCount</c> out.
/// </para>
///
/// <para>
/// <b>The company reference is an id, not an entity</b>, and is resolved at load: an office whose company has no
/// <see cref="CompanyDocument"/> is a refusal, because the entity an <c>Office.Company</c> points at would not
/// exist.
/// </para>
/// </summary>
public sealed class OfficeDocument
{
    public Guid Id { get; set; }

    /// <summary>The office's network id (<c>office_created</c>).</summary>
    public long NetworkId { get; set; }

    /// <summary><c>Office.Company</c> as a network id (<c>office_created</c>), resolved against the company documents at load.</summary>
    public long CompanyNetworkId { get; set; }

    /// <summary><c>Office.OfficeName</c> (<c>office_created</c>, <c>office_updated</c>).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary><c>Office.Capacity</c> (<c>office_created</c>, <c>office_updated</c>).</summary>
    public int Capacity { get; set; }

    /// <summary><c>Office.OperatingCostPerCycle</c> (<c>office_created</c>, <c>office_updated</c>).</summary>
    public long OperatingCostCents { get; set; }

    /// <summary><c>Office.IsClosed</c> (<c>office_closed</c>). A closed office is never removed: the fact says so.</summary>
    public bool IsClosed { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
