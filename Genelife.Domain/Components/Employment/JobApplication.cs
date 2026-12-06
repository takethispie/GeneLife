using Arch.Core;
using Genelife.Enums;

namespace Genelife.Components.Employment;

/// <summary>
/// Component representing a job application linking an applicant to a job posting
/// </summary>
public record struct JobApplication
{
    /// <summary>
    /// The application's own identity (P1g). It is <b>not</b> a network id — an application is not addressable from
    /// the client and never enters the world's id registry — and it is not the (applicant, posting) pair either:
    /// a rejected applicant may apply to the same posting again, so the world can hold two applications for one pair.
    /// The id is minted here, carried by every application fact (<c>job_application_submitted</c>,
    /// <c>job_application_resolved</c>, <c>job_application_removed</c>) and keyed by the application document.
    /// </summary>
    public Guid Id;

    public Entity Applicant;
    public Entity JobPosting;
    public Entity Company;
    public string Position;
    public DateTime ApplicationDate;
    public ApplicationStatus Status;
    public float MatchScore;

    /// <summary>
    /// Simulation tick the application was created on. Used by the retention
    /// sweep to order resolved applications oldest-first (never wall clock,
    /// which is non-deterministic under fast-forward). Mirrors
    /// <see cref="JobPosting.PostedAtTick"/>.
    /// </summary>
    public long CreatedTick;

    public JobApplication(Entity applicant, Entity jobPosting, float matchScore = 0f, long createdTick = 0)
        : this(applicant, jobPosting, string.Empty, Entity.Null, matchScore, createdTick)
    {
    }

    public JobApplication(Entity applicant, Entity jobPosting, string position, Entity company, float matchScore = 0f, long createdTick = 0)
    {
        Id = Guid.NewGuid();
        Applicant = applicant;
        JobPosting = jobPosting;
        Company = company;
        Position = position;
        ApplicationDate = DateTime.UtcNow;
        Status = ApplicationStatus.Pending;
        MatchScore = matchScore;
        CreatedTick = createdTick;
    }
}
