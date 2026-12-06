using Genelife.Api.Models;
using Genelife.Messages.Events;
using Marten;
using Marten.Events.Projections;

namespace Genelife.Api.Projections;

/// <summary>
/// The organisation fold (P1g, <c>docs/plans/event-sourced-world-state.md</c> §5): the offices a company runs, the
/// postings it advertises and the applications it receives, onto <see cref="OfficeDocument"/>,
/// <see cref="JobPostingDocument"/> and <see cref="JobApplicationDocument"/>. The columns it writes are exactly what
/// <c>WorldRestoreService</c> reads to build <c>Office</c>, <c>JobPosting</c> and <c>JobApplication</c> without the
/// world snapshot.
///
/// <para>
/// <b>Creation is the only place a row appears, and the removals are what keep it from growing.</b> An office row
/// is created by <c>office_created</c> and never deleted (a closed office is a row with a flag — the entity
/// survives); a posting row is created by <c>job_posting_opened</c> and deleted by <c>job_posting_closed</c> with
/// <c>Removed</c>; an application row is created by <c>job_application_submitted</c> and deleted by
/// <c>job_application_removed</c>, which the retention sweep and a company's deletion now emit. Without that last
/// pair the projection would keep every application the world had ever swept — the leak the sweep exists to bound,
/// moved from the ECS world into the document table.
/// </para>
///
/// <para>
/// <b>Open seats are a fold of seat movements.</b> A posting's <c>OpenSeats</c> is the sum of
/// <c>job_seat_reserved</c> minus <c>job_seat_released</c>; every writer of the counter states its movement, which is
/// why the count resolves exactly and the seat entities can stay derived. <c>TotalSeats</c> rides the same two facts
/// when a resize changed it, because a resize is the only thing that moves the total after creation.
/// </para>
/// </summary>
public sealed partial class OrganisationProjection : EventProjection
{
    // ---- office --------------------------------------------------------------------------------------

    public Task Project(OfficeCreated e, IDocumentOperations ops)
    {
        if (e.OfficeId == 0)
            return Task.CompletedTask;

        ops.Store(new OfficeDocument
        {
            Id = DocumentIds.ForNetworkId(e.OfficeId),
            NetworkId = (long)e.OfficeId,
            CompanyNetworkId = (long)e.CompanyId,
            Name = e.Name,
            Capacity = e.Capacity,
            OperatingCostCents = e.OperatingCostCents,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        return Task.CompletedTask;
    }

    public Task Project(OfficeUpdated e, IDocumentOperations ops) =>
        UpdateOffice(ops, e.OfficeId, document =>
        {
            document.Name = e.Name;
            document.Capacity = e.Capacity;
            document.OperatingCostCents = e.OperatingCostCents;
        });

    /// <summary>A closed office is not removed: the entity outlives its closure and so does its row.</summary>
    public Task Project(OfficeClosed e, IDocumentOperations ops) =>
        UpdateOffice(ops, e.OfficeId, document => document.IsClosed = true);

    // ---- posting -------------------------------------------------------------------------------------

    /// <summary>
    /// A posting opens. The open-seat count is deliberately <b>not</b> set from <see cref="JobPostingOpened.Seats"/>:
    /// <c>JobPostingRepository.Open</c> emits <c>job_seat_reserved</c> for the same seats immediately after this
    /// fact, and folding both would count them twice. The count is the fold of seat movements from zero.
    /// </summary>
    public Task Project(JobPostingOpened e, IDocumentOperations ops)
    {
        if (e.PostingId == 0)
            return Task.CompletedTask;

        ops.Store(new JobPostingDocument
        {
            Id = DocumentIds.ForNetworkId(e.PostingId),
            NetworkId = (long)e.PostingId,
            CompanyNetworkId = (long)e.CompanyId,
            OfficeNetworkId = (long)e.OfficeId,
            Position = e.Position,
            SalaryCents = e.SalaryCents,
            Requirements = e.RequirementFlags,
            TotalSeats = e.Seats,
            PostedAtTick = e.Tick,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        return Task.CompletedTask;
    }

    public Task Project(JobSeatReserved e, IDocumentOperations ops) =>
        UpdatePosting(ops, e.PostingId, document =>
        {
            document.OpenSeats += e.Seats;
            if (e.TotalSeats > 0)
                document.TotalSeats = e.TotalSeats;
        });

    public Task Project(JobSeatReleased e, IDocumentOperations ops) =>
        UpdatePosting(ops, e.PostingId, document =>
        {
            document.OpenSeats = Math.Max(0, document.OpenSeats - e.Seats);
            if (e.TotalSeats > 0)
                document.TotalSeats = e.TotalSeats;
        });

    public Task Project(JobPostingSalaryAdjusted e, IDocumentOperations ops) =>
        UpdatePosting(ops, e.PostingId, document => document.SalaryCents = e.SalaryCents);

    /// <summary>
    /// A posting closed. <b>Removed</b> is the half the loader needs: a posting that filled its last seat is still a
    /// posting (its row stays, at zero open seats, which is what <c>IsClosed</c> is derived from at load), while a
    /// posting that was destroyed must not come back.
    /// </summary>
    public Task Project(JobPostingClosed e, IDocumentOperations ops)
    {
        if (e.PostingId == 0)
            return Task.CompletedTask;

        return e.Removed
            ? DeleteJobPosting(ops, e.PostingId)
            : UpdatePosting(ops, e.PostingId, document => document.OpenSeats = 0);
    }

    // ---- application ---------------------------------------------------------------------------------

    /// <summary>
    /// A genos applied. The application's own identity is the one the fact mints — this is the only entity in the
    /// family whose key is not a network id (see <c>JobApplicationDocument</c>).
    /// </summary>
    public Task Project(JobApplicationSubmitted e, IDocumentOperations ops)
    {
        if (e.ApplicationId == Guid.Empty)
            return Task.CompletedTask;

        ops.Store(new JobApplicationDocument
        {
            Id = e.ApplicationId,
            ApplicationId = e.ApplicationId,
            ApplicantNetworkId = (long)e.ApplicantNetworkId,
            PostingNetworkId = (long)e.PostingNetworkId,
            CompanyNetworkId = (long)e.CompanyNetworkId,
            Position = e.Position,
            Status = "Pending",
            MatchScore = e.MatchScore,
            ApplicationDate = e.ApplicationDate,
            CreatedTick = e.Tick,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        return Task.CompletedTask;
    }

    /// <summary>An application's status after it changed: accepted by a hire, rejected by anything else.</summary>
    public async Task Project(JobApplicationResolved e, IDocumentOperations ops)
    {
        if (e.ApplicationId == Guid.Empty)
            return;

        var document = await ops.LoadAsync<JobApplicationDocument>(e.ApplicationId);
        if (document is null)
            return;

        document.Status = e.Status;
        document.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(document);
    }

    /// <summary>An application left the world: the retention sweep destroyed it, or its company was deleted.</summary>
    public Task Project(JobApplicationRemoved e, IDocumentOperations ops)
    {
        if (e.ApplicationId == Guid.Empty)
            return Task.CompletedTask;

        ops.Delete<JobApplicationDocument>(e.ApplicationId);
        return Task.CompletedTask;
    }

    // ---- the company's own removal -------------------------------------------------------------------

    /// <summary>
    /// A company was deleted: its offices, postings and applications were destroyed with it
    /// (<c>CompanyRepository.Delete</c>), so their documents go too. Without this cascade the office, posting and
    /// application documents would outlive the company that names them, and the load — which resolves every one of
    /// those references and <b>refuses</b> one it cannot — would refuse an office whose company document was deleted
    /// on purpose.
    /// </summary>
    public async Task Project(CompanyDeleted e, IDocumentOperations ops)
    {
        if (e.NetworkId == 0)
            return;

        var company = (long)e.NetworkId;

        foreach (var office in await ops.Query<OfficeDocument>()
                     .Where(document => document.CompanyNetworkId == company)
                     .ToListAsync())
        {
            ops.Delete<OfficeDocument>(office.Id);
        }

        foreach (var posting in await ops.Query<JobPostingDocument>()
                     .Where(document => document.CompanyNetworkId == company)
                     .ToListAsync())
        {
            await DeleteJobPosting(ops, (ulong)posting.NetworkId);
        }

        foreach (var application in await ops.Query<JobApplicationDocument>()
                     .Where(document => document.CompanyNetworkId == company)
                     .ToListAsync())
        {
            ops.Delete<JobApplicationDocument>(application.Id);
        }
    }

    // ---- helpers -------------------------------------------------------------------------------------

    /// <summary>
    /// Deletes a posting's row and the applications that named it. A destroyed posting's applications were rejected
    /// and destroyed with it by the same path (<c>CompanyRepository.Delete</c>) or left behind by
    /// <c>JobPostingRepository.Close</c>; either way no application can outlive the posting it applied to — the
    /// loader would refuse it by name.
    /// </summary>
    private static async Task DeleteJobPosting(IDocumentOperations ops, ulong postingId)
    {
        ops.Delete<JobPostingDocument>(DocumentIds.ForNetworkId(postingId));

        var postingNetworkId = (long)postingId;
        var applications = await ops.Query<JobApplicationDocument>()
            .Where(document => document.PostingNetworkId == postingNetworkId)
            .ToListAsync();

        foreach (var application in applications)
            ops.Delete<JobApplicationDocument>(application.Id);
    }

    private static async Task UpdateOffice(
        IDocumentOperations ops,
        ulong officeId,
        Action<OfficeDocument> update)
    {
        if (officeId == 0)
            return;

        var document = await ops.LoadAsync<OfficeDocument>(DocumentIds.ForNetworkId(officeId));
        if (document is null)
            return;

        update(document);
        document.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(document);
    }

    private static async Task UpdatePosting(
        IDocumentOperations ops,
        ulong postingId,
        Action<JobPostingDocument> update)
    {
        if (postingId == 0)
            return;

        var document = await ops.LoadAsync<JobPostingDocument>(DocumentIds.ForNetworkId(postingId));
        if (document is null)
            return;

        update(document);
        document.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(document);
    }
}
