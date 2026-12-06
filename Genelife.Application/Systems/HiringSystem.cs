using Arch.Core;
using Arch.Core.Extensions;
using System.Numerics;
using Genelife.Components.Company;
using Genelife.Components.Employment;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Components.Life;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Messages.Events;
using Genelife.Values;

namespace Genelife.Application.Systems;

/// <summary>
/// Job application and hiring pipeline. Hiring charges a recruitment fee,
/// respects company solvency and freezes, and updates the EmploymentIndex.
///
/// Follows collect -> decide -> apply so no structural changes happen while
/// iterating a query.
/// </summary>
public class HiringSystem : ISimulationSystem
{
    private readonly World world;
    private readonly EmploymentIndex index;
    private readonly EconomyContext? economy;
    private readonly QueryDescription jobPostingsQuery;
    private readonly QueryDescription openPositionsQuery;
    private readonly QueryDescription jobSeekersQuery;
    private readonly QueryDescription applicationsQuery;
    private readonly int cadenceInterval;

    public HiringSystem(World world, EmploymentIndex index, int cadenceInterval = 25, EconomyContext? economy = null)
    {
        this.world = world;
        this.index = index;
        this.economy = economy;
        this.cadenceInterval = cadenceInterval;
        jobPostingsQuery = new QueryDescription().WithAll<JobPosting>();
        openPositionsQuery = new QueryDescription().WithAll<OpenPosition>();
        // PlayerControlled is NOT excluded: an offline player's genos seeks work like
        // an NPC. Online players are skipped per-entity in CollectSeekers instead.
        jobSeekersQuery = new QueryDescription().WithAll<JobSeeker>().WithNone<Employee, Components.Gen.Dead>();
        applicationsQuery = new QueryDescription().WithAll<JobApplication>();
    }

    public string Name => "Hiring";
    public int Order => 400;
    public Cadence Cadence => new(cadenceInterval <= 0 ? 1 : cadenceInterval);

    /// <summary>
    /// Retention bound for resolved (Accepted/Rejected) applications. A
    /// still-unemployed genos re-applies on every pass, so without a bound the
    /// world accumulates one entity per seeker per cadence forever (614k of
    /// 625k entities at tick 100k on a 5000-population run). Pending
    /// applications are never swept. Mirrors <c>LifeContext.MortalityLog</c>'s
    /// 2000-record cap.
    /// </summary>
    public const int MaxResolvedApplications = 2_000;

    void ISimulationSystem.Update(in SimulationContext context) => Update(context.Tick);

    public void Update() => Update(0);

    public void Update(long tick)
    {
        var postings = CollectPostings();
        var openSeats = CollectOpenSeats();
        var seekers = CollectSeekers();
        var pendingApplicants = CollectPendingApplicants();

        var newApplications = DecideApplications(tick, postings, seekers, pendingApplicants);
        var hirePlan = DecideHires(postings, openSeats);

        foreach (var application in newApplications)
        {
            world.Create(application);

            // P1g: an application is created by a tick-time decision, and nothing stated it — so a reloaded world
            // could not rebuild the pending applications this same pass reads back next cycle.
            economy?.Emit(new JobApplicationSubmitted(
                application.Id,
                CompanyAccountService.NetworkIdOf(world, application.Applicant),
                CompanyAccountService.NetworkIdOf(world, application.JobPosting),
                CompanyAccountService.NetworkIdOf(world, application.Company),
                application.Position,
                application.MatchScore,
                application.ApplicationDate,
                tick));
        }

        foreach (var hire in hirePlan.Hires)
        {
            if (!world.IsAlive(hire.Applicant) || !world.IsAlive(hire.PostingEntity))
            {
                Reject(hire.ApplicationEntity, tick, "posting-gone");
                continue;
            }

            if (!TryHire(tick, hire))
            {
                Reject(hire.ApplicationEntity, tick, "hired-refused");
                continue;
            }

            Accept(hire.ApplicationEntity, tick);

            if (world.IsAlive(hire.SeatEntity))
                world.Destroy(hire.SeatEntity);

            ref var posting = ref world.Get<JobPosting>(hire.PostingEntity);
            posting.OpenSeats = Math.Max(0, posting.OpenSeats - 1);
            var postingNetworkId = world.Has<NetworkId>(hire.PostingEntity)
                ? world.Get<NetworkId>(hire.PostingEntity).Value
                : 0UL;
            var companyNetworkId = CompanyAccountService.NetworkIdOf(world, posting.Company);

            // P1g: the seat stopped being open. "Released" means the open-seat count fell — a hire fills a seat,
            // and a resize lowers the count; both are the same movement of the same counter, which is why the
            // posting's open-seat count is a fold of these two facts and nothing carries it.
            economy?.Emit(new JobSeatReleased(postingNetworkId, 1, posting.TotalSeats));

            if (posting.OpenSeats == 0)
            {
                posting.IsClosed = true;
                economy?.Emit(new JobPostingClosed(postingNetworkId, companyNetworkId, tick));
            }
        }

        foreach (var appEntity in hirePlan.RejectedApplications)
            Reject(appEntity, tick, "not-selected");

        SweepResolvedApplications(tick);
    }

    private List<(Entity Entity, JobPosting Posting)> CollectPostings()
    {
        var postings = new List<(Entity Entity, JobPosting Posting)>();
        world.Query(in jobPostingsQuery, (Entity entity, ref JobPosting posting) =>
        {
            if (!posting.IsClosed)
                postings.Add((entity, posting));
        });
        return postings;
    }

    private Dictionary<Entity, List<Entity>> CollectOpenSeats()
    {
        var seats = new Dictionary<Entity, List<Entity>>();
        world.Query(in openPositionsQuery, (Entity entity, ref OpenPosition seat) =>
        {
            // GLF-86: a seat held for a player arrival is not a seat the town's own population may take —
            // the same rule the housing reserve applies. It stays a real OpenPosition, so the player read
            // still counts it as an opening; only this AI hire path is blind to it.
            if (world.Has<HeldForArrival>(entity))
                return;

            if (!seats.TryGetValue(seat.Posting, out var list))
            {
                list = new List<Entity>();
                seats[seat.Posting] = list;
            }
            list.Add(entity);
        });
        return seats;
    }

    private List<(Entity Entity, JobSeeker Seeker)> CollectSeekers()
    {
        var seekers = new List<(Entity Entity, JobSeeker Seeker)>();
        world.Query(in jobSeekersQuery, (Entity entity, ref JobSeeker seeker) =>
        {
            // An online player's genos applies for work through player intents, not
            // the AI; an absent one is an NPC and is served here.
            if (GenosPresence.IsOnline(world, entity))
                return;

            if (seeker.IsLookingForWork)
                seekers.Add((entity, seeker));
        });
        return seekers;
    }

    private HashSet<Entity> CollectPendingApplicants()
    {
        var applicants = new HashSet<Entity>();
        world.Query(in applicationsQuery, (ref JobApplication app) =>
        {
            if (app.Status == ApplicationStatus.Pending)
                applicants.Add(app.Applicant);
        });
        return applicants;
    }

    private List<JobApplication> DecideApplications(
        long tick,
        List<(Entity Entity, JobPosting Posting)> postings,
        List<(Entity Entity, JobSeeker Seeker)> seekers,
        HashSet<Entity> pendingApplicants)
    {
        var newApplications = new List<JobApplication>();

        foreach (var (seekerEntity, seeker) in seekers)
        {
            if (pendingApplicants.Contains(seekerEntity))
                continue;

            Entity bestJobEntity = default;
            JobPosting bestJob = default;
            float bestScore = 0f;

            foreach (var (jobEntity, jobPosting) in postings)
            {
                var score = CalculateMatchScore(seekerEntity, seeker, jobPosting);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestJob = jobPosting;
                    bestJobEntity = jobEntity;
                }
            }

            if (bestScore > 0.3f)
            {
                newApplications.Add(new JobApplication(
                    seekerEntity,
                    bestJobEntity,
                    bestJob.Position ?? string.Empty,
                    bestJob.Company,
                    bestScore,
                    tick));
            }
        }

        return newApplications;
    }

    private HirePlan DecideHires(
        List<(Entity Entity, JobPosting Posting)> postings,
        Dictionary<Entity, List<Entity>> openSeats)
    {
        var plan = new HirePlan();

        var pending = new List<(Entity AppEntity, JobApplication Application)>();
        world.Query(in applicationsQuery, (Entity entity, ref JobApplication app) =>
        {
            if (app.Status == ApplicationStatus.Pending)
                pending.Add((entity, app));
        });

        var applicationsByJob = pending
            .GroupBy(a => a.Application.JobPosting)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.Application.MatchScore).ToList());

        foreach (var (jobPostingEntity, applications) in applicationsByJob)
        {
            if (!world.IsAlive(jobPostingEntity))
                continue;

            ref var jobPosting = ref world.Get<JobPosting>(jobPostingEntity);
            if (jobPosting.IsClosed)
            {
                foreach (var (appEntity, _) in applications)
                    plan.RejectedApplications.Add(appEntity);
                continue;
            }

            if (!openSeats.TryGetValue(jobPostingEntity, out var seats))
                seats = new List<Entity>();

            var hired = 0;
            foreach (var (appEntity, application) in applications)
            {
                if (hired >= seats.Count)
                    break;
                if (!world.IsAlive(application.Applicant))
                    continue;

                plan.Hires.Add(new HireDecision(
                    application.Applicant,
                    jobPostingEntity,
                    jobPosting,
                    seats[hired],
                    appEntity));
                hired++;
            }

            foreach (var (appEntity, _) in applications.Skip(hired))
                plan.RejectedApplications.Add(appEntity);
        }

        return plan;
    }

    private bool TryHire(long tick, HireDecision hire)
    {
        if (economy is not null)
        {
            if (!economy.Accounts.TryGet(hire.Posting.Company, out var account))
                return false;

            if (account.State is CompanySolvency.Insolvent or CompanySolvency.Bankrupt ||
                account.HiringFrozen ||
                account.Arrears.IsPositive)
                return false;

            var fee = (hire.Posting.SalaryPerCycle * economy.Options.RecruitmentRate)
                .Max(Money.FromUnits(1m));

            if (!economy.Accounts.TryDebit(
                    hire.Posting.Company,
                    fee,
                    LedgerKind.RecruitmentCost,
                    Guid.NewGuid(),
                    EconomyAccountIds.Government,
                    "recruitment.fee",
                    tick))
                return false;

            economy.Government.Balance += fee;
            economy.Emit(new RecruitmentFeeCharged(
                CompanyAccountService.NetworkIdOf(world, hire.Posting.Company),
                CompanyAccountService.NetworkIdOf(world, hire.Applicant),
                fee.Cents,
                tick));
        }

        var employee = new Employee(
            hire.Posting.Company,
            hire.Posting.Office,
            hire.Posting.Position,
            hire.Posting.SalaryPerCycle);

        employee.HiredAtTick = tick;
        world.Add(hire.Applicant, employee);

        if (!world.Has<Wallet>(hire.Applicant))
            world.Add(hire.Applicant, new Wallet(Money.Zero));

        if (world.Has<JobSeeker>(hire.Applicant))
            world.Remove<JobSeeker>(hire.Applicant);

        if (!world.Has<EmploymentRecord>(hire.Applicant))
            world.Add(hire.Applicant, new EmploymentRecord(tick));
        if (!world.Has<WorkSchedule>(hire.Applicant))
            world.Add(hire.Applicant, new WorkSchedule(hire.Posting.Office));

        if (world.Has<UnemploymentRecord>(hire.Applicant))
        {
            world.Remove<UnemploymentRecord>(hire.Applicant);
            economy?.Emit(new UnemploymentEnded(
                CompanyAccountService.NetworkIdOf(world, hire.Applicant),
                "hired",
                tick));
        }

        index.Add(hire.Posting.Company, hire.Applicant);

        // P1c: the hire states the office, the starting seniority band and the tick, which is what an
        // Employee component needs and what no other fact carried.
        economy?.Emit(new EmployeeHired(
            CompanyAccountService.NetworkIdOf(world, hire.Posting.Company),
            CompanyAccountService.NetworkIdOf(world, hire.Applicant),
            hire.Posting.Position,
            hire.Posting.SalaryPerCycle.Cents,
            CompanyAccountService.NetworkIdOf(world, employee.Office),
            employee.Seniority.ToString(),
            tick));
        economy?.Emit(new JobSearchStateChanged(
            CompanyAccountService.NetworkIdOf(world, hire.Applicant), false, 0, "hired", tick));

        return true;
    }

    /// <summary>
    /// Hires one explicitly chosen applicant (a player accepting an offer)
    /// through the same seat, solvency, freeze, fee and index path as the NPC
    /// hiring pass.
    /// </summary>
    /// <param name="mayTakeHeldSeat">
    /// True when a PLAYER life is being hired (enrolment's grant, or the player's own apply verb): a seat in
    /// the arrival reserve is exactly what they are meant to take. The simulation's own hires never pass it,
    /// so the reserve is genuinely reserved and not silently consumed by the town (GLF-86).
    /// </param>
    public bool TryHireApplicant(
        Entity applicant,
        Entity postingEntity,
        long tick,
        out string? error,
        bool mayTakeHeldSeat = false)
    {
        error = null;

        if (!world.IsAlive(applicant) || world.Has<Components.Gen.Dead>(applicant))
        {
            error = "That genos is not available.";
            return false;
        }
        if (world.Has<Employee>(applicant))
        {
            error = "That genos is already employed.";
            return false;
        }
        if (!world.IsAlive(postingEntity) || !world.Has<JobPosting>(postingEntity))
        {
            error = "That posting no longer exists.";
            return false;
        }

        var posting = world.Get<JobPosting>(postingEntity);
        if (posting.IsClosed || posting.OpenSeats <= 0)
        {
            error = "That posting is no longer open.";
            return false;
        }

        var seat = Entity.Null;
        var heldSeat = Entity.Null;
        world.Query(in openPositionsQuery, (Entity entity, ref OpenPosition open) =>
        {
            if (open.Posting != postingEntity)
                return;
            if (world.Has<HeldForArrival>(entity))
            {
                // GLF-86: remembered, but only taken by a player life — a simulation hire that quietly
                // consumed a reserved seat would empty the reserve without anyone noticing.
                if (heldSeat == Entity.Null)
                    heldSeat = entity;
                return;
            }
            if (seat == Entity.Null)
                seat = entity;
        });
        if (seat == Entity.Null && mayTakeHeldSeat)
            seat = heldSeat;
        if (seat == Entity.Null)
        {
            error = "There are no open seats for that posting.";
            return false;
        }

        var hire = new HireDecision(applicant, postingEntity, posting, seat, Entity.Null);
        if (!TryHire(tick, hire))
        {
            error = "The company could not hire right now.";
            return false;
        }

        if (world.IsAlive(seat))
            world.Destroy(seat);

        posting = world.Get<JobPosting>(postingEntity);
        posting.OpenSeats = Math.Max(0, posting.OpenSeats - 1);
        var postingNetwork = world.Has<NetworkId>(postingEntity)
            ? world.Get<NetworkId>(postingEntity).Value
            : 0UL;

        // P1g: the seat stopped being open (see the NPC pass below for why this is JobSeatReleased).
        economy?.Emit(new JobSeatReleased(postingNetwork, 1, posting.TotalSeats));

        if (posting.OpenSeats == 0)
        {
            posting.IsClosed = true;
            economy?.Emit(new JobPostingClosed(
                postingNetwork,
                CompanyAccountService.NetworkIdOf(world, posting.Company),
                tick));
        }
        world.Get<JobPosting>(postingEntity) = posting;
        return true;
    }

    private void Accept(Entity appEntity, long tick)
    {
        if (world.IsAlive(appEntity))
            world.Get<JobApplication>(appEntity).Status = ApplicationStatus.Accepted;
        Resolved(appEntity, ApplicationStatus.Accepted, "hired", tick);
    }

    private void Reject(Entity appEntity, long tick, string reason)
    {
        if (world.IsAlive(appEntity))
            world.Get<JobApplication>(appEntity).Status = ApplicationStatus.Rejected;
        Resolved(appEntity, ApplicationStatus.Rejected, reason, tick);
    }

    /// <summary>
    /// States an application's new status (P1g). Nothing did: a hiring pass could accept or reject every pending
    /// application and leave only its own arithmetic behind, so a reloaded world came back with the statuses that
    /// happened to be in the last snapshot rather than the ones the facts chose.
    /// </summary>
    private void Resolved(Entity appEntity, ApplicationStatus status, string reason, long tick)
    {
        if (economy is null || !world.IsAlive(appEntity) || !world.Has<JobApplication>(appEntity))
            return;

        var application = world.Get<JobApplication>(appEntity);
        economy.Emit(new JobApplicationResolved(
            application.Id,
            CompanyAccountService.NetworkIdOf(world, application.JobPosting),
            CompanyAccountService.NetworkIdOf(world, application.Company),
            status.ToString(),
            reason,
            tick));
    }

    /// <summary>
    /// Drops the oldest resolved applications once more than
    /// <see cref="MaxResolvedApplications"/> are retained. Pending applications
    /// are always kept. Resolved applications are only history (the admin read
    /// and audited detail), so a bounded window is enough; the entity is the
    /// leak and must be destroyed, not merely re-marked. Ordered oldest-first
    /// by sim tick with the entity id as a deterministic tiebreaker so the
    /// retained set is reproducible for a given seed.
    /// </summary>
    private void SweepResolvedApplications(long tick)
    {
        var resolved = new List<(Entity Entity, long CreatedTick, int Id, Guid ApplicationId)>();
        world.Query(in applicationsQuery, (Entity entity, ref JobApplication app) =>
        {
            if (app.Status != ApplicationStatus.Pending)
                resolved.Add((entity, app.CreatedTick, entity.Id, app.Id));
        });

        if (resolved.Count <= MaxResolvedApplications)
            return;

        resolved.Sort(static (a, b) =>
        {
            var byTick = a.CreatedTick.CompareTo(b.CreatedTick);
            return byTick != 0 ? byTick : a.Id.CompareTo(b.Id);
        });

        var excess = resolved.Count - MaxResolvedApplications;
        for (var i = 0; i < excess; i++)
        {
            if (!world.IsAlive(resolved[i].Entity))
                continue;

            // P1g: the sweep destroys an application, so it has to say so — otherwise the projection keeps the
            // document of every application the world has ever dropped, which is the same leak in a slower place.
            economy?.Emit(new JobApplicationRemoved(resolved[i].ApplicationId, "retention-sweep", tick));
            world.Destroy(resolved[i].Entity);
        }
    }

    private float CalculateMatchScore(Entity seekerEntity, JobSeeker seeker, JobPosting posting)
    {
        var score = 0f;

        if (posting.Requirements != Skill.None)
        {
            var required = BitOperations.PopCount((uint)posting.Requirements);
            var matchingSkills = BitOperations.PopCount((uint)(posting.Requirements & seeker.Skills));
            var skillMatch = required > 0 ? (float)matchingSkills / required : 1f;

            if (world.Has<SkillProfile>(seekerEntity))
            {
                var profile = world.Get<SkillProfile>(seekerEntity);
                var proficiency = RequiredProficiency(profile, posting.Requirements);
                score += skillMatch * 0.25f + Math.Clamp(proficiency, 0f, 1f) * 0.15f;
            }
            else
            {
                score += skillMatch * 0.4f;
            }
        }
        else
        {
            score += 0.4f;
        }

        var desired = Math.Max(seeker.DesiredSalary.Cents, 1L);
        var salaryRatio = posting.SalaryPerCycle.Cents / (float)desired;
        score += Math.Min(salaryRatio, 1f) * 0.6f;

        return score;
    }

    private static float RequiredProficiency(SkillProfile profile, Skill requirements)
    {
        var total = 0f;
        var count = 0;
        foreach (var family in SkillProfile.Families)
        {
            if (!requirements.HasFlag(family))
                continue;
            total += profile.Get(family);
            count++;
        }
        return count > 0 ? total / count : 0f;
    }

    private sealed class HirePlan
    {
        public List<HireDecision> Hires { get; } = new();
        public List<Entity> RejectedApplications { get; } = new();
    }

    private readonly record struct HireDecision(
        Entity Applicant,
        Entity PostingEntity,
        JobPosting Posting,
        Entity SeatEntity,
        Entity ApplicationEntity);
}
