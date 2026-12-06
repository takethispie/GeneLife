namespace Genelife.Api.Models;

/// <summary>
/// One job application's state (P1g, <c>docs/plans/event-sourced-world-state.md</c> §5): who applied, to which
/// posting and company, for which position, with what match score, when, and what its status is now.
///
/// <para>
/// <b>Why an application gets its own document rather than riding on its posting's or company's.</b> It carries
/// an identity of its own — see <see cref="ApplicationId"/> — and it is created, resolved and swept
/// independently of the posting it names (a posting that fills its last seat rejects the rest of its
/// applications one by one, and the retention sweep destroys them oldest-first). A list on the posting would be
/// rewritten whole on every one of those movements, and a company with a few thousand retained applications would
/// make every application fact rewrite the company's account row.
/// </para>
///
/// <para>
/// <b>Why the identity is not the (applicant, posting) pair.</b> A rejected applicant may apply to the same
/// posting again — the pending set excludes only <i>pending</i> applications — so the world can hold two
/// applications for one pair, and a pair-keyed document would silently merge them. <see cref="ApplicationId"/> is
/// a Guid minted when the application is created and carried by every fact about it.
/// </para>
///
/// <para>
/// <b>The applicant, posting and company are ids</b>, resolved at load: an application whose posting or applicant
/// has no document is a refusal (P1g's guard), because the entity it connects would not exist.
/// </para>
/// </summary>
public sealed class JobApplicationDocument
{
    public Guid Id { get; set; }

    /// <summary>
    /// <c>JobApplication.Id</c> — the application's own identity, minted at creation and stated by
    /// <c>job_application_submitted</c>. It is <b>not</b> a network id: an application is not addressable from
    /// the client and has no entity id of its own in the world's registry.
    /// </summary>
    public Guid ApplicationId { get; set; }

    /// <summary><c>JobApplication.Applicant</c> as a network id (<c>job_application_submitted</c>).</summary>
    public long ApplicantNetworkId { get; set; }

    /// <summary><c>JobApplication.JobPosting</c> as a network id (<c>job_application_submitted</c>).</summary>
    public long PostingNetworkId { get; set; }

    /// <summary><c>JobApplication.Company</c> as a network id (<c>job_application_submitted</c>).</summary>
    public long CompanyNetworkId { get; set; }

    /// <summary><c>JobApplication.Position</c> (<c>job_application_submitted</c>).</summary>
    public string Position { get; set; } = string.Empty;

    /// <summary><c>JobApplication.Status</c> as the enum's name: Pending on submission, then the resolution's status.</summary>
    public string Status { get; set; } = "Pending";

    /// <summary><c>JobApplication.MatchScore</c> (<c>job_application_submitted</c>).</summary>
    public float MatchScore { get; set; }

    /// <summary><c>JobApplication.ApplicationDate</c> (wall clock, stated by <c>job_application_submitted</c>).</summary>
    public DateTime ApplicationDate { get; set; }

    /// <summary><c>JobApplication.CreatedTick</c> — the simulation tick, which is what the retention sweep orders by.</summary>
    public long CreatedTick { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
