using System.Diagnostics;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Arch.Core;
using Arch.Core.Extensions;
using Genelife.Api.Appearance;
using Genelife.Api.Consumption;
using Genelife.Application.Causes;
using Genelife.Api.DTOs;
using Genelife.Api.Social;
using Genelife.Appearance;
using Genelife.Api.Persistence;
using Genelife.Api.Snapshots;
using Genelife.Api.Commands;
using Genelife.Api.Repositories;
using Genelife.Components.Company;
using Genelife.Components.Consumption;
using Genelife.Consumption;
using Genelife.Components.Employment;
using Genelife.Components.Family;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Life;
using Genelife.Components.Map;
using Genelife.Components.Player;
using Genelife.Components.Social;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Family;
using Genelife.Housing;
using Genelife.Life;
using Genelife.Map;
using Genelife.Map.Store;
using Genelife.Map.Store.Commands;
using Genelife.Messages.Events;
using Genelife.Player;
using Genelife.Social;
using Genelife.Application.Systems;
using Genelife.Values;
using Microsoft.Extensions.Logging;

namespace Genelife.Api.Services;

/// <summary>
/// The lifecycle and population read models: lifecycle status/summary, the genos
/// lifecycle page, schools, pensions, mortality and the population history.
/// <para>
/// Assumes the caller holds the engine lock: every member is invoked from a
/// <c>SimulationEngine</c> lock scope, and this class never takes the lock itself.
/// </para>
/// </summary>
internal sealed class LifecycleQueries
{
    private readonly SimulationEngine engine;

    public LifecycleQueries(SimulationEngine engine) => this.engine = engine;

    private EconomyContext? economy => engine.EconomyUnlocked;
    private World? world => engine.WorldUnlocked;
    private SimulationClock clock => engine.ClockState;
    private long tick => engine.TickUnlocked;
    private NetworkIdRegistry networkIds => engine.NetworkIdsUnlocked;
    private PlayerRegistry playerRegistry => engine.PlayerRegistryUnlocked;

    private static ulong GetNetworkId(World world, Entity entity) => SimulationEngine.GetNetworkId(world, entity);
    private static ulong? NullableId(World world, Entity entity) => SimulationEngine.NullableId(world, entity);
    private static ulong NetworkIdOf(World world, Entity entity) => SimulationEngine.NetworkIdOf(world, entity);
    private static decimal Median(List<int> values) => SimulationEngine.Median(values);
    private RelationshipIndex relationshipIndex => engine.RelationshipIndexUnlocked;

    public LifecycleStatus BuildLifecycleStatus()
    {
        var status = new LifecycleStatus();
        if (world is null || economy is null)
            return status;

        var stages = new int[4];
        var ages = new List<int>();
        var healthTotal = 0f;
        var healthCount = 0;

        world.Query(in new QueryDescription().WithAll<Lifecycle, Alive>().WithNone<Dead>(),
            (Entity entity, ref Lifecycle lifecycle, ref Alive alive) =>
            {
                stages[(int)lifecycle.Stage]++;
                ages.Add(alive.Age);
                if (world.Has<Health>(entity))
                {
                    healthTotal += world.Get<Health>(entity).Value;
                    healthCount++;
                }
            });

        ages.Sort();
        var total = ages.Count;
        status.TotalGenoses = total;
        status.Education = stages[(int)LifeStage.Education];
        status.Work = stages[(int)LifeStage.Work];
        status.Retirement = stages[(int)LifeStage.Retirement];
        status.Elderly = stages[(int)LifeStage.Elderly];
        status.AverageAge = total > 0 ? (decimal)ages.Sum() / total : 0m;
        status.MedianAge = Median(ages);
        status.AverageHealth = healthCount > 0 ? (decimal)healthTotal / healthCount : 0m;

        var enrolled = 0;
        var unenrolled = 0;
        world.Query(in new QueryDescription().WithAll<Enrollment>().WithNone<Dead>(),
            (ref Enrollment enrollment) =>
            {
                if (enrollment.IsUnenrolled)
                    unenrolled++;
                else
                    enrolled++;
            });
        status.StudentsEnrolled = enrolled;
        status.UnenrolledStudents = unenrolled;
        var schoolAge = total > 0 ? ages.Count(age => age >= economy.Life.Policy.SchoolStartAge &&
                                                      age < economy.Life.Policy.WorkStartAge) : 0;
        status.EnrollmentRate = schoolAge > 0 ? enrolled / (decimal)schoolAge : 1m;

        var employed = 0;
        world.Query(in new QueryDescription().WithAll<Employee>().WithNone<Dead>(),
            (ref Employee _) => employed++);
        var unemployed = 0;
        world.Query(in new QueryDescription().WithAll<Lifecycle, JobSeeker>().WithNone<Employee, Dead>(),
            (ref Lifecycle lifecycle) =>
            {
                if (lifecycle.Stage == LifeStage.Work)
                    unemployed++;
            });
        status.Employed = employed;
        status.Unemployed = unemployed;
        status.UnemploymentRate = status.Work > 0 ? unemployed / (decimal)status.Work : 0m;

        world.Query(in new QueryDescription().WithAll<School>(), (ref School _) => status.Schools++);

        var pensions = BuildPensions(includeMembers: false);
        status.PensionFund = pensions.FundBalance;
        status.PensionLiabilities = pensions.ProjectedLiabilities;
        status.PensionFundingRatio = pensions.FundingRatio;
        status.AveragePension = pensions.AverageMonthlyPension;
        status.PensionReplacementRate = pensions.ReplacementRate;
        status.MortalityRecords = economy.Life.MortalityLog.Count;
        status.RetiredThisYear = economy.Life.RetiredThisYear;
        status.DeathsThisYear = economy.Life.DeathsThisYear;
        status.ArrivalsThisYear = economy.Life.ArrivalsThisYear;
        status.GraduatesThisYear = economy.Life.GraduatesThisYear;

        var workingAge = status.Work;
        var oldAge = status.Retirement + status.Elderly;
        status.WorkingAgeShare = total > 0 ? workingAge / (decimal)total : 0m;
        status.OldAgeDependencyRatio = workingAge > 0 ? oldAge / (decimal)workingAge : 0m;

        var deaths = economy.Life.MortalityLog.Select(record => record.Age).ToList();
        status.LifeExpectancy = deaths.Count > 0 ? (decimal)deaths.Average() : status.AverageAge;

        var latest = economy.Life.MetricHistory.Count > 0 ? economy.Life.MetricHistory[^1] : null;
        status.LatestSnapshot = latest is null ? null : MapPopulation(latest);

        var policy = economy.Life.Policy;
        status.Policy = new StagePolicyStatus
        {
            SchoolStartAge = policy.SchoolStartAge,
            WorkStartAge = policy.WorkStartAge,
            RetirementAge = policy.RetirementAge,
            ElderlyAge = policy.ElderlyAge,
            MaxAge = policy.MaxAge
        };

        var immigration = economy.Life.Immigration;
        var state = economy.Life.ImmigrationState;
        status.Immigration = new ImmigrationStatus
        {
            TargetPopulation = immigration.TargetPopulation,
            Enabled = immigration.Enabled,
            ArrivalsThisYear = state.ArrivalsThisYear,
            ArrivalBudget = state.ArrivalBudget,
            Pending = state.Pending.Count,
            CancelledThisYear = state.CancelledThisYear,
            Paused = state.Paused
        };

        status.Health = PopulationHealth.Evaluate(latest)
            .Select(check => new LifecycleHealthCheckStatus
            {
                Name = check.Name,
                Level = check.Level,
                Detail = check.Detail
            })
            .ToList();

        return status;
    }

    /// <summary>
    /// Lightweight lifecycle aggregate for the frequently polled world-data
    /// endpoint. It uses the index and the last yearly snapshot instead of
    /// scanning every genos and pension account.
    /// </summary>
    public LifecycleStatus BuildLifecycleSummary()
    {
        return BuildLifecycleSummaryLocked();
    }

    /// <summary>
    /// The <see cref="BuildLifecycleSummary"/> body for a caller that already holds the world
    /// (the read-locked /api/data build cannot upgrade a read lock to a write lock).
    /// </summary>
    public LifecycleStatus BuildLifecycleSummaryLocked()
    {
        var status = new LifecycleStatus();
        if (world is null || economy is null)
            return status;

        var index = economy.Life.Index;
        var latest = economy.Life.MetricHistory.Count > 0 ? economy.Life.MetricHistory[^1] : null;

        status.TotalGenoses = index.TotalLiving;
        status.Education = index.StageCount(LifeStage.Education);
        status.Work = index.StageCount(LifeStage.Work);
        status.Retirement = index.StageCount(LifeStage.Retirement);
        status.Elderly = index.StageCount(LifeStage.Elderly);
        status.StudentsEnrolled = index.EnrolledStudents;
        status.UnenrolledStudents = index.UnenrolledStudents;

        // The age/ratio fields below are read from the LAST YEARLY SNAPSHOT, while TotalGenoses is the
        // LIVE lifecycle index. They describe two different moments. When the live index reports no
        // living genoses, that snapshot describes a population that no longer exists; serving its ages
        // next to totalGenoses=0 makes the summary self-contradictory (a collapsed world read as
        // "0 genoses but averageAge 49.89"). Only apply the snapshot fields when there are living
        // genoses for them to describe (t_b2bcf696).
        if (latest is not null && status.TotalGenoses > 0)
        {
            status.AverageAge = latest.AverageAge;
            status.MedianAge = latest.MedianAge;
            status.AverageHealth = latest.AverageHealth;
            status.WorkingAgeShare = latest.WorkingAgeShare;
            status.OldAgeDependencyRatio = latest.OldAgeDependencyRatio;
            status.Employed = latest.Employed;
            status.Unemployed = latest.Unemployed;
            status.UnemploymentRate = latest.Work > 0
                ? latest.Unemployed / (decimal)latest.Work
                : 0m;
            status.EnrollmentRate = latest.StudentsEnrolled > 0
                ? latest.StudentsEnrolled / (decimal)Math.Max(1, latest.Education)
                : 0m;
            status.PensionFundingRatio = latest.PensionFundingRatio;
            status.PensionReplacementRate = latest.PensionReplacementRate;
            status.LifeExpectancy = latest.LifeExpectancy;
        }

        status.PensionFund = economy.Pension.Balance.Units;
        status.GraduatesThisYear = economy.Life.GraduatesThisYear;
        status.RetiredThisYear = economy.Life.RetiredThisYear;
        status.DeathsThisYear = economy.Life.DeathsThisYear;
        status.ArrivalsThisYear = economy.Life.ArrivalsThisYear;
        status.MortalityRecords = economy.Life.MortalityLog.Count;

        world.Query(in new QueryDescription().WithAll<School>(), (ref School _) => status.Schools++);

        var policy = economy.Life.Policy;
        status.Policy = new StagePolicyStatus
        {
            SchoolStartAge = policy.SchoolStartAge,
            WorkStartAge = policy.WorkStartAge,
            RetirementAge = policy.RetirementAge,
            ElderlyAge = policy.ElderlyAge,
            MaxAge = policy.MaxAge
        };

        var immigration = economy.Life.Immigration;
        var state = economy.Life.ImmigrationState;
        status.Immigration = new ImmigrationStatus
        {
            TargetPopulation = immigration.TargetPopulation,
            Enabled = immigration.Enabled,
            ArrivalsThisYear = state.ArrivalsThisYear,
            ArrivalBudget = state.ArrivalBudget,
            Pending = state.Pending.Count,
            CancelledThisYear = state.CancelledThisYear,
            Paused = state.Paused
        };

        status.Health = PopulationHealth.Evaluate(latest)
            .Select(check => new LifecycleHealthCheckStatus
            {
                Name = check.Name,
                Level = check.Level,
                Detail = check.Detail
            })
            .ToList();

        var traitIssues = TraitInvariants.Verify(world);
        if (traitIssues.Count == 0)
        {
            status.Health.Add(new LifecycleHealthCheckStatus
            {
                Name = "traits",
                Level = "Pass",
                Detail = "All living genoses have valid trait sets"
            });
        }
        else
        {
            status.Health.AddRange(traitIssues.Select(issue => new LifecycleHealthCheckStatus
            {
                Name = issue.Name,
                Level = issue.Level,
                Detail = issue.Detail
            }));
        }

        var relationshipIssues = RelationshipInvariants.Verify(world, relationshipIndex);
        if (relationshipIssues.Count == 0)
        {
            status.Health.Add(new LifecycleHealthCheckStatus
            {
                Name = "relationships",
                Level = "Pass",
                Detail = "Relationship edges and mirrors are consistent"
            });
        }
        else
        {
            status.Health.AddRange(relationshipIssues.Select(issue => new LifecycleHealthCheckStatus
            {
                Name = issue.Name,
                Level = issue.Level,
                Detail = issue.Detail
            }));
        }

        status.Health.AddRange(ReproductionInvariants.Verify(world, relationshipIndex, economy)
            .Select(issue => new LifecycleHealthCheckStatus
            {
                Name = issue.Name,
                Level = issue.Level,
                Detail = issue.Detail
            }));
        status.Health.AddRange(ContinuityInvariants.Verify(world, relationshipIndex, economy)
            .Select(issue => new LifecycleHealthCheckStatus
            {
                Name = issue.Name,
                Level = issue.Level,
                Detail = issue.Detail
            }));

        return status;
    }

    public List<GenosLifecycleStatus> BuildLifecycleGenoses(int take = 500, int skip = 0, string? stageFilter = null)
    {
        var result = new List<GenosLifecycleStatus>();
        if (world is null || economy is null)
            return result;

        LifeStage? filter = Enum.TryParse<LifeStage>(stageFilter, ignoreCase: true, out var parsed)
            ? parsed
            : null;

        world.Query(in new QueryDescription().WithAll<GenName, Alive, NetworkId>(),
            (Entity entity, ref GenName name, ref Alive alive, ref NetworkId nid) =>
            {
                var stage = world.Has<Lifecycle>(entity)
                    ? world.Get<Lifecycle>(entity).Stage
                    : economy.Life.Policy.StageFor(alive.Age);
                if (filter is { } required && stage != required)
                    return;
                var row = new GenosLifecycleStatus
                {
                    NetworkId = nid.Value,
                    Name = name.Name,
                    Age = alive.Age,
                    Stage = stage.ToString(),
                    Health = world.Has<Health>(entity) ? (decimal)world.Get<Health>(entity).Value : 0m,
                    IsDead = world.Has<Dead>(entity)
                };

                if (world.Has<Lifecycle>(entity))
                {
                    var lifecycle = world.Get<Lifecycle>(entity);
                    row.AgeTicks = lifecycle.AgeTicks;
                    row.StageEnteredTick = lifecycle.StageEnteredTick;
                    row.LastTransitionCause = lifecycle.LastCause.ToString();
                }

                if (world.Has<SkillProfile>(entity))
                {
                    var profile = world.Get<SkillProfile>(entity);
                    row.SkillTotal = (decimal)profile.Total;
                    row.TopSkill = TopSkill(profile);
                }

                if (world.Has<Enrollment>(entity))
                {
                    var enrollment = world.Get<Enrollment>(entity);
                    row.IsUnenrolled = enrollment.IsUnenrolled;
                    row.IsEnrolled = !enrollment.IsUnenrolled;
                    row.Attendance = (decimal)enrollment.Attendance;
                    row.MonthsAttended = enrollment.MonthsAttended;
                    if (world.IsAlive(enrollment.School) && world.Has<School>(enrollment.School))
                    {
                        row.School = world.Get<School>(enrollment.School).Name;
                        row.SchoolNetworkId = GetNetworkId(world, enrollment.School);
                    }
                }

                if (world.Has<Employee>(entity))
                {
                    var employee = world.Get<Employee>(entity);
                    row.IsEmployed = true;
                    row.Position = employee.Position;
                    row.Seniority = employee.Seniority.ToString();
                    row.Salary = employee.SalaryPerCycle.Units;
                    if (world.IsAlive(employee.Company) && world.Has<CompanyName>(employee.Company))
                        row.Employer = world.Get<CompanyName>(employee.Company).Name;
                }

                if (world.Has<EmploymentRecord>(entity))
                {
                    var record = world.Get<EmploymentRecord>(entity);
                    row.Performance = (decimal)record.Performance;
                    row.Warnings = record.Warnings;
                }

                if (world.Has<WorkSchedule>(entity))
                    row.IsAtWork = world.Get<WorkSchedule>(entity).IsAtWork;

                row.IsLookingForWork = world.Has<JobSeeker>(entity);
                if (world.Has<RetirementIncome>(entity))
                {
                    var income = world.Get<RetirementIncome>(entity);
                    row.MonthlyPension = income.MonthlyPension.Units;
                    row.RetirementFund = income.FundReference;
                    row.PensionReduced = income.Reduced;
                }

                if (world.Has<UnemploymentRecord>(entity))
                    row.UnemploymentCycle = world.Get<UnemploymentRecord>(entity).CyclesClaimed;

                if (economy.Housing.HouseholdByGenos.TryGetValue(entity, out var household))
                    row.HouseholdNetworkId = GetNetworkId(world, household);

                if (world.Has<Traits>(entity))
                {
                    var traits = world.Get<Traits>(entity);
                    row.HasTraits = true;
                    row.EyeColor = traits.EyeColor.ToString();
                    row.HairColor = traits.HairColor.ToString();
                    row.Handedness = traits.Handedness.ToString();
                    row.Morphotype = traits.Morphotype.ToString();
                    row.Aptitude = traits.Aptitude.ToString();
                    row.HeightPotential = traits.HeightPotential.ToString();
                    row.Sex = traits.Sex.ToString();
                    row.Temperament = traits.Temperament.ToString();
                }

                result.Add(row);
            });

        return result
            .OrderBy(row => row.Stage)
            .ThenBy(row => row.NetworkId)
            .Skip(Math.Max(0, skip))
            .Take(Math.Clamp(take, 1, 2_000))
            .ToList();
    }

    public List<SchoolStatus> BuildSchools()
    {
        var result = new List<SchoolStatus>();
        if (world is null)
            return result;

        var attendance = new Dictionary<Entity, (float Total, int Count)>();
        world.Query(in new QueryDescription().WithAll<Enrollment>().WithNone<Dead>(),
            (ref Enrollment enrollment) =>
            {
                if (enrollment.IsUnenrolled)
                    return;
                attendance.TryGetValue(enrollment.School, out var stat);
                attendance[enrollment.School] = (stat.Total + enrollment.Attendance, stat.Count + 1);
            });

        world.Query(in new QueryDescription().WithAll<School, NetworkId>(),
            (Entity entity, ref School school, ref NetworkId nid) =>
            {
                var owner = string.Empty;
                if (world.IsAlive(school.Owner) && world.Has<CompanyName>(school.Owner))
                    owner = world.Get<CompanyName>(school.Owner).Name;

                var average = attendance.TryGetValue(entity, out var stat) && stat.Count > 0
                    ? stat.Total / stat.Count
                    : 0f;

                result.Add(new SchoolStatus
                {
                    NetworkId = nid.Value,
                    Name = school.Name,
                    District = school.District,
                    Capacity = school.Capacity,
                    Enrolled = school.Enrolled,
                    Attendance = (decimal)average,
                    Quality = (decimal)school.Quality,
                    Emphasis = school.Emphasis.ToString(),
                    MonthlyCost = school.MonthlyCost.Units,
                    OwnerNetworkId = school.Owner == Entity.Null ? null : GetNetworkId(world, school.Owner),
                    Owner = owner
                });
            });

        return result.OrderBy(row => row.Name).ToList();
    }

    public PensionStatus BuildPensions(bool includeMembers = true)
    {
        var status = new PensionStatus();
        if (world is null || economy is null)
            return status;

        status.FundBalance = economy.Pension.Balance.Units;
        status.PaidThisCycle = economy.Pension.PayoutsThisCycle.Units;
        status.ShortfallThisCycle = economy.Pension.Shortfall.Units;
        status.FundingRatio = economy.Life.PensionFundingRatio(economy.Pension.Balance);

        var pensionTotal = Money.Zero;
        var pensionCount = 0;
        var reduced = 0;

        world.Query(in new QueryDescription().WithAll<GenName, Alive, NetworkId, PensionAccount>().WithNone<Dead>(),
            (Entity entity, ref GenName name, ref Alive alive, ref NetworkId nid,
                ref PensionAccount account) =>
            {
                var contributions = account.EmployeeContributions + account.EmployerContributions;
                status.Members++;
                status.TotalContributions += contributions.Units;
                status.ProjectedLiabilities += economy.Life.Pensions
                    .ProjectedLiability(account, economy.Life.Policy).Units;

                if (world.Has<RetirementIncome>(entity))
                {
                    var income = world.Get<RetirementIncome>(entity);
                    pensionTotal += income.MonthlyPension;
                    pensionCount++;
                    if (income.Reduced)
                        reduced++;
                    if (includeMembers)
                    {
                        status.MemberDetail.Add(new PensionMemberStatus
                        {
                            NetworkId = nid.Value,
                            Name = name.Name,
                            Age = alive.Age,
                            MonthlyPension = income.MonthlyPension.Units,
                            Contributions = contributions.Units,
                            ContributingCycles = account.ContributingCycles,
                            MeansTested = income.MeansTested,
                            Reduced = income.Reduced
                        });
                    }
                }
            });

        status.AverageMonthlyPension = pensionCount > 0
            ? pensionTotal.Units / pensionCount
            : 0m;
        var monthsPerCycle = Math.Max(1, clock.TicksPerPayCycle / clock.TicksPerMonth);
        var monthlyBase = economy.Life.Careers.BaseSalary.Units / monthsPerCycle;
        status.ReplacementRate = monthlyBase > 0 ? status.AverageMonthlyPension / monthlyBase : 0m;
        status.ReducedThisCycle = reduced;
        status.MemberDetail = status.MemberDetail
            .OrderByDescending(member => member.MonthlyPension)
            .ThenBy(member => member.Name)
            .ToList();
        return status;
    }

    public List<MortalityRecordStatus> BuildMortality(int take = 100)
    {
        if (economy is null)
            return new List<MortalityRecordStatus>();

        return economy.Life.MortalityLog
            .OrderByDescending(record => record.Tick)
            .ThenByDescending(record => record.GenosNetworkId)
            .Take(Math.Clamp(take, 1, 1000))
            .Select(record => new MortalityRecordStatus
            {
                Tick = record.Tick,
                GenosNetworkId = record.GenosNetworkId,
                Name = record.Name,
                Age = record.Age,
                Cause = record.Cause.ToString(),
                Wealth = record.Wealth
            })
            .ToList();
    }

    public List<PopulationSnapshotStatus> BuildPopulationHistory(int years = 20)
    {
        if (economy is null)
            return new List<PopulationSnapshotStatus>();

        return economy.Life.MetricHistory
            .TakeLast(Math.Clamp(years, 1, 50))
            .Select(MapPopulation)
            .ToList();
    }

    public LifecycleOverviewResponse BuildLifecycleOverview() => new()
    {
        Status = BuildLifecycleStatus(),
        Schools = BuildSchools(),
        Pensions = BuildPensions(),
        Mortality = BuildMortality(100),
        PopulationHistory = BuildPopulationHistory(20)
    };

    private static PopulationSnapshotStatus MapPopulation(PopulationSnapshot snapshot) => new()
    {
        Tick = snapshot.Tick,
        Year = snapshot.Year,
        Total = snapshot.Total,
        Education = snapshot.Education,
        Work = snapshot.Work,
        Retirement = snapshot.Retirement,
        Elderly = snapshot.Elderly,
        StudentsEnrolled = snapshot.StudentsEnrolled,
        GraduatesThisYear = snapshot.GraduatesThisYear,
        Employed = snapshot.Employed,
        Unemployed = snapshot.Unemployed,
        RetiredThisYear = snapshot.RetiredThisYear,
        DeathsThisYear = snapshot.DeathsThisYear,
        ArrivalsThisYear = snapshot.ArrivalsThisYear,
        AverageAge = snapshot.AverageAge,
        MedianAge = snapshot.MedianAge,
        AverageHealth = snapshot.AverageHealth,
        AverageAgeAtDeath = snapshot.AverageAgeAtDeath,
        LifeExpectancy = snapshot.LifeExpectancy,
        PensionReplacementRate = snapshot.PensionReplacementRate,
        PensionFundingRatio = snapshot.PensionFundingRatio,
        WorkingAgeShare = snapshot.WorkingAgeShare,
        OldAgeDependencyRatio = snapshot.OldAgeDependencyRatio,
        PyramidBuckets = snapshot.PyramidBuckets.ToList(),
        DeathCauses = snapshot.DeathCauses
            .Select(cause => new DeathCauseStatus { Cause = cause.Cause, Count = cause.Count })
            .ToList()
    };

    private static string TopSkill(SkillProfile profile)
    {
        var best = string.Empty;
        var value = 0f;
        foreach (var skill in SkillProfile.Families)
        {
            var proficiency = profile.Get(skill);
            if (proficiency > value)
            {
                value = proficiency;
                best = skill.ToString();
            }
        }
        return best;
    }
}
