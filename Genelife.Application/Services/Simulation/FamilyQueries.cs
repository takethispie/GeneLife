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
/// The family read models: status/health/performance, pregnancies, children,
/// guardianships, household composition, family genos pages, relationships and the
/// attraction explanation.
/// <para>
/// Assumes the caller holds the engine lock: every member is invoked from a
/// <c>SimulationEngine</c> lock scope, and this class never takes the lock itself.
/// </para>
/// </summary>
internal sealed class FamilyQueries
{
    private readonly SimulationEngine engine;

    public FamilyQueries(SimulationEngine engine) => this.engine = engine;

    private EconomyContext? economy => engine.EconomyUnlocked;
    private World? world => engine.WorldUnlocked;
    private SimulationClock clock => engine.ClockState;
    private long tick => engine.TickUnlocked;
    private NetworkIdRegistry networkIds => engine.NetworkIdsUnlocked;
    private PlayerRegistry playerRegistry => engine.PlayerRegistryUnlocked;
    private RelationshipIndex relationshipIndex => engine.RelationshipIndexUnlocked;
    private PregnancyIndex pregnancyIndex => engine.PregnancyIndexUnlocked;
    private RelationshipCache relationshipCache => engine.RelationshipCacheUnlocked;
    private RelationshipOptions relationshipOptions => engine.RelationshipOptionsUnlocked;
    private TrustService? trustService => engine.TrustServiceUnlocked;
    private Metrics metrics => engine.MetricsUnlocked;

    private static ulong GetNetworkId(World world, Entity entity) => SimulationEngine.GetNetworkId(world, entity);
    private static ulong? NullableId(World world, Entity entity) => SimulationEngine.NullableId(world, entity);
    private static string Name(World world, Entity entity) => SimulationEngine.Name(world, entity);
    private static ulong NetworkIdOf(World world, Entity entity) => SimulationEngine.NetworkIdOf(world, entity);

    public FamilyStatus BuildFamilyStatus()
    {
        var status = new FamilyStatus
        {
            SeedPartnershipShare = relationshipOptions.SeedPartnershipShare,
            SameSexPairingAllowed = relationshipOptions.AllowSameSexPairing,
            CohabitOnPairing = relationshipOptions.CohabitOnPairing
        };
        if (world is null || economy is null)
            return status;

        var adults = 0;
        var minors = 0;
        world.Query(in new QueryDescription().WithAll<Alive>().WithNone<Dead>(),
            (Entity entity, ref Alive alive) =>
            {
                if (alive.Age < 18)
                    minors++;
                else
                    adults++;
            });

        status.Population = adults + minors;
        status.Adults = adults;
        status.Minors = minors;
        status.BirthsThisYear = economy.Life.BirthsThisYear;
        status.BirthRate = adults + minors > 0
            ? status.BirthsThisYear * 1_000m / (adults + minors)
            : 0m;
        status.NaturalChange = economy.Life.BirthsThisYear - economy.Life.DeathsThisYear;
        status.InheritancePaidThisYear = economy.Life.InheritancePaidThisYear.Units;
        status.TrustReleasedThisYear = economy.Life.TrustReleasedThisYear.Units;
        status.MinorTrustTotal = trustService?.TotalHeld().Units ?? 0m;
        var latestPopulation = economy.Life.MetricHistory.Count > 0
            ? economy.Life.MetricHistory[^1]
            : null;
        status.Orphans = latestPopulation?.Orphans ?? 0;
        status.StateCareChildren = latestPopulation?.StateCareChildren ?? 0;
        status.ReplacementRate = latestPopulation?.ReplacementRate ?? 0m;
        status.PairedGenoses = relationshipsCount(genos => relationshipIndex.PartnersOf(genos).Count > 0);
        status.SingleAdults = Math.Max(0, adults - status.PairedGenoses);
        status.PartnershipRate = adults > 0 ? status.PairedGenoses / (decimal)adults : 0m;
        status.Traits = BuildTraitDistribution();
        status.Households = BuildHouseholdCompositions();
        status.Projection = new ProjectionStalenessStatus
        {
            Source = "live",
            LiveTick = tick,
            ProjectedTick = null,
            IsStale = false,
            Detail = "Family read model reads live simulation state; Marten projections are history."
        };
        status.Performance = BuildFamilyPerformanceStatus();

        world.Query(in new QueryDescription().WithAll<Relationship>(),
            (Entity _, ref Relationship relationship) =>
            {
                switch (relationship.Kind)
                {
                    case RelationshipKind.Parent:
                        status.ParentEdges++;
                        break;
                    case RelationshipKind.Guardian:
                        status.GuardianEdges++;
                        break;
                    case RelationshipKind.Partner:
                        status.Partnerships++;
                        break;
                    case RelationshipKind.ExPartner:
                        status.ExPartnerships++;
                        break;
                }
            });
        status.Partnerships /= 2;
        status.ExPartnerships /= 2;

        var issues = new List<FamilyHealthCheckStatus>();
        var traitIssues = TraitInvariants.Verify(world);
        issues.AddRange(traitIssues.Select(issue => new FamilyHealthCheckStatus
        {
            Name = issue.Name,
            Level = issue.Level,
            Detail = issue.Detail
        }));

        var relationshipIssues = RelationshipInvariants.Verify(world, relationshipIndex);
        if (relationshipIssues.Count == 0)
        {
            issues.Add(new FamilyHealthCheckStatus
            {
                Name = "relationships",
                Level = "Pass",
                Detail = "Relationship edges and mirrors are consistent"
            });
        }
        else
        {
            issues.AddRange(relationshipIssues.Select(issue => new FamilyHealthCheckStatus
            {
                Name = issue.Name,
                Level = issue.Level,
                Detail = issue.Detail
            }));
        }

        var reproductionIssues = ReproductionInvariants.Verify(world, relationshipIndex, economy);
        issues.AddRange(reproductionIssues.Select(issue => new FamilyHealthCheckStatus
        {
            Name = issue.Name,
            Level = issue.Level,
            Detail = issue.Detail
        }));

        var continuityIssues = ContinuityInvariants.Verify(world, relationshipIndex, economy);
        issues.AddRange(continuityIssues.Select(issue => new FamilyHealthCheckStatus
        {
            Name = issue.Name,
            Level = issue.Level,
            Detail = issue.Detail
        }));

        if (traitIssues.Count == 0)
        {
            issues.Add(new FamilyHealthCheckStatus
            {
                Name = "traits",
                Level = "Pass",
                Detail = "Trait invariants pass"
            });
        }

        var stateCare = 0;
        world.Query(in new QueryDescription().WithAll<StateCare>(),
            (Entity entity, ref StateCare care) =>
            {
                stateCare++;
                if (world.Has<Alive>(entity) && world.Get<Alive>(entity).Age < economy.Life.Policy.WorkStartAge &&
                    relationshipIndex.GuardiansOf(entity).Count == 0 &&
                    relationshipIndex.ParentsOf(entity).Any(parent => world.IsAlive(parent) && !world.Has<Dead>(parent)))
                {
                    issues.Add(new FamilyHealthCheckStatus
                    {
                        Name = "state-care-with-parent",
                        Level = "Warn",
                        Detail = "A child with a living parent is still in state care.",
                        EntityNetworkId = GetNetworkId(world, entity),
                        EntityKind = "genos",
                        Link = $"/family?genos={GetNetworkId(world, entity)}"
                    });
                }
            });

        issues.Add(new FamilyHealthCheckStatus
        {
            Name = "state-care",
            Level = "Pass",
            Detail = $"{stateCare} minor(s) in state care"
        });

        var candidateCount = relationshipCache.Candidates.Values.Sum(candidates => candidates.Count);
        var candidateCap = relationshipOptions.MaxCandidatesPerGenos;
        var eligibleSingles = relationshipCache.Candidates.Count;
        issues.Add(new FamilyHealthCheckStatus
        {
            Name = "candidate-budget",
            Level = eligibleSingles > 0 && candidateCount > eligibleSingles * candidateCap ? "Fail" : "Pass",
            Detail = $"{candidateCount} candidate(s) across {eligibleSingles} eligible genos(s); cap {candidateCap} per genos."
        });

        issues.Add(new FamilyHealthCheckStatus
        {
            Name = "projection",
            Level = status.Projection.IsStale ? "Warn" : "Pass",
            Detail = status.Projection.Detail
        });

        status.Health = issues;
        return status;
    }

    public List<FamilyHealthCheckStatus> BuildFamilyHealth() => BuildFamilyStatus().Health;

    public FamilyPerformanceStatus BuildFamilyPerformanceStatus()
    {
        var snapshot = metrics.Snapshot();
        var counts = relationshipCache.Candidates.Values
            .Select(candidates => candidates.Count)
            .OrderBy(count => count)
            .ToList();
        var worst = snapshot.Systems
            .OrderByDescending(system => system.AverageMilliseconds)
            .FirstOrDefault();

        return new FamilyPerformanceStatus
        {
            LastTickMilliseconds = snapshot.LastTickMilliseconds,
            P95TickMilliseconds = snapshot.P95TickMilliseconds,
            P99TickMilliseconds = snapshot.P99TickMilliseconds,
            AllocatedBytesPerTick = snapshot.AllocatedBytesPerTick,
            CandidateGenoses = counts.Count,
            CandidateAverage = counts.Count > 0 ? (int)Math.Round(counts.Average()) : 0,
            CandidateP95 = Percentile(counts, 0.95),
            CandidateMax = counts.Count > 0 ? counts[^1] : 0,
            CandidateCap = relationshipOptions.MaxCandidatesPerGenos,
            WorstSystem = worst?.Name ?? string.Empty,
            WorstSystemAverageMilliseconds = worst?.AverageMilliseconds ?? 0
        };
    }

    private static int Percentile(List<int> values, double percentile)
    {
        if (values.Count == 0)
            return 0;
        var rank = (int)Math.Ceiling(percentile * values.Count) - 1;
        return values[Math.Clamp(rank, 0, values.Count - 1)];
    }

    public TraitDistributionStatus BuildTraitDistribution()
    {
        var result = new TraitDistributionStatus();
        if (world is null)
            return result;

        var distribution = TraitDistribution.Calculate(world);
        result.Population = distribution.Population;
        result.WithTraits = distribution.WithTraits;
        result.MissingTraits = distribution.MissingTraits;
        result.FemaleShare = distribution.FemaleShare;
        result.MutationEvents = 0;
        result.Migrated = 0;

        foreach (var category in distribution.Counts.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var total = category.Value.Values.Sum();
            result.Categories.Add(new TraitCategoryStatus
            {
                Name = category.Key,
                Values = category.Value
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new TraitValueStatus
                    {
                        Value = pair.Key,
                        Count = pair.Value,
                        Share = total > 0 ? pair.Value / (decimal)total : 0m
                    })
                    .ToList()
            });
        }

        return result;
    }

    public List<HouseholdCompositionStatus> BuildHouseholdCompositions()
    {
        var result = new List<HouseholdCompositionStatus>();
        if (world is null || economy is null)
            return result;

        var households = new List<Entity>();
        world.Query(in new QueryDescription().WithAll<Household>(),
            (Entity entity, ref Household _) => households.Add(entity));
        households.Sort((a, b) => GetNetworkId(world, a).CompareTo(GetNetworkId(world, b)));

        foreach (var householdEntity in households)
        {
            var household = world.Get<Household>(householdEntity);
            var members = economy.Housing.GetMembers(householdEntity);
            var children = 0;
            var dependants = 0;
            var earners = 0;
            foreach (var member in members)
            {
                if (!world.IsAlive(member))
                    continue;
                if (world.Has<Alive>(member) && world.Get<Alive>(member).Age < 18)
                    children++;
                if (PregnancyService.IsDependent(world, member))
                    dependants++;
                if (world.Has<Employee>(member))
                    earners++;
            }

            var unit = household.Unit != Entity.Null && world.IsAlive(household.Unit)
                ? world.Get<HousingUnit>(household.Unit)
                : default;
            result.Add(new HouseholdCompositionStatus
            {
                NetworkId = GetNetworkId(world, householdEntity),
                HeadNetworkId = GetNetworkId(world, household.Head),
                Head = NameOf(household.Head),
                Members = members.Count,
                Children = children,
                Dependants = dependants,
                Earners = earners,
                Capacity = household.Unit == Entity.Null ? 0 : unit.Capacity,
                OccupantCount = household.Unit == Entity.Null ? 0 : unit.OccupantCount,
                Overcrowded = household.Unit != Entity.Null && unit.IsOvercrowded,
                UnitNetworkId = household.Unit == Entity.Null ? null : GetNetworkId(world, household.Unit),
                Unit = household.Unit == Entity.Null ? string.Empty : $"Unit {GetNetworkId(world, household.Unit)}",
                Tenure = household.Tenure.ToString()
            });
        }

        return result;
    }

    public int relationshipsCount(Func<Entity, bool> predicate)
    {
        var count = 0;
        world!.Query(in new QueryDescription().WithAll<Alive>().WithNone<Dead>(),
            (Entity entity, ref Alive _) =>
            {
                if (predicate(entity))
                    count++;
            });
        return count;
    }

    public List<PregnancyStatusDto> BuildPregnancies() => BuildPregnancyPage().Pregnancies;

    public PregnancyPageStatus BuildPregnancyPage(bool activeOnly = false, int take = 500, int skip = 0)
    {
        var page = new PregnancyPageStatus
        {
            ActiveOnly = activeOnly,
            Take = Math.Clamp(take, 1, 500),
            Skip = Math.Max(0, skip)
        };
        if (world is null || economy is null)
            return page;

        var pregnancies = new List<PregnancyStatusDto>();
        world.Query(in new QueryDescription().WithAll<Pregnancy, NetworkId>(),
            (Entity entity, ref Pregnancy pregnancy, ref NetworkId networkId) =>
            {
                if (activeOnly &&
                    pregnancy.Status is not (PregnancyStatus.Active or PregnancyStatus.ReadyToBirth))
                    return;

                pregnancies.Add(BuildPregnancyStatus(pregnancy, networkId.Value));
            });

        pregnancies.Sort((a, b) => a.NetworkId.CompareTo(b.NetworkId));
        page.Total = pregnancies.Count;
        page.Pregnancies = pregnancies.Skip(page.Skip).Take(page.Take).ToList();
        return page;
    }

    public PregnancyStatusDto? BuildPregnancy(ulong pregnancyId)
    {
        if (world is null || economy is null ||
            !networkIds.TryGetEntity(new NetworkId(pregnancyId), out var entity) ||
            !world.IsAlive(entity) || !world.Has<Pregnancy>(entity))
            return null;

        return BuildPregnancyStatus(world.Get<Pregnancy>(entity), pregnancyId);
    }

    public List<PregnancyStatusDto> BuildPregnanciesForGenos(ulong genosId)
    {
        var result = new List<PregnancyStatusDto>();
        if (world is null || economy is null ||
            !networkIds.TryGetEntity(new NetworkId(genosId), out var genos))
            return result;

        world.Query(in new QueryDescription().WithAll<Pregnancy, NetworkId>(),
            (Entity _, ref Pregnancy pregnancy, ref NetworkId networkId) =>
            {
                if (pregnancy.CarryingParent != genos && pregnancy.OtherParent != genos)
                    return;
                result.Add(BuildPregnancyStatus(pregnancy, networkId.Value));
            });

        result.Sort((a, b) => a.NetworkId.CompareTo(b.NetworkId));
        return result;
    }

    public PregnancyStatusDto BuildPregnancyStatus(Pregnancy pregnancy, ulong networkId)
    {
        var remaining = Math.Max(
            0,
            (int)Math.Ceiling((pregnancy.DueTick - tick) / (double)economy!.Clock.TicksPerMonth));
        return new PregnancyStatusDto
        {
            NetworkId = networkId,
            CarryingParentNetworkId = NetworkIdOf(world!, pregnancy.CarryingParent),
            OtherParentNetworkId = NetworkIdOf(world!, pregnancy.OtherParent),
            CarryingParentName = NameOf(pregnancy.CarryingParent),
            OtherParentName = NameOf(pregnancy.OtherParent),
            ConceivedTick = pregnancy.ConceivedTick,
            DueTick = pregnancy.DueTick,
            MonthsRemaining = remaining,
            RiskBasisPoints = pregnancy.RiskBasisPoints,
            Status = pregnancy.Status.ToString(),
            Source = pregnancy.Source.ToString(),
            ChildrenExpected = pregnancy.ChildrenExpected,
            Complications = pregnancy.Complications,
            CareMonths = pregnancy.CareMonths,
            MissedCareMonths = pregnancy.MissedCareMonths,
            CarePaid = pregnancy.CarePaid.Units,
            CareArrears = pregnancy.CareArrears.Units,
            ResolvedTick = pregnancy.ResolvedTick
        };
    }

    public List<ChildStatusDto> BuildChildren() => BuildChildPage().Children;

    public ChildPageStatus BuildChildPage(
        string? ageBand = null,
        ulong? guardianId = null,
        int take = 500,
        int skip = 0)
    {
        var page = new ChildPageStatus
        {
            AgeBand = ageBand,
            Take = Math.Clamp(take, 1, 500),
            Skip = Math.Max(0, skip)
        };
        if (world is null || economy is null)
            return page;

        var workAge = economy.Life.Policy.WorkStartAge;
        var children = new List<ChildStatusDto>();
        world.Query(in new QueryDescription().WithAll<Alive, NetworkId>().WithNone<Dead>(),
            (Entity entity, ref Alive alive, ref NetworkId networkId) =>
            {
                if (alive.Age >= workAge)
                    return;
                if (!MatchesAgeBand(alive.Age, ageBand))
                    return;

                var guardian = relationshipIndex.GuardiansOf(entity).FirstOrNull();
                if (guardianId is not null && NetworkIdOf(world, guardian) != guardianId.Value)
                    return;

                children.Add(BuildChildStatus(entity, alive, networkId.Value));
            });

        children.Sort((a, b) => a.NetworkId.CompareTo(b.NetworkId));
        page.Total = children.Count;
        page.Children = children.Skip(page.Skip).Take(page.Take).ToList();
        return page;
    }

    public ChildStatusDto? BuildChild(ulong childId)
    {
        if (world is null || economy is null ||
            !networkIds.TryGetEntity(new NetworkId(childId), out var entity) ||
            !world.IsAlive(entity) || world.Has<Dead>(entity) ||
            !world.Has<Alive>(entity) ||
            world.Get<Alive>(entity).Age >= economy.Life.Policy.WorkStartAge)
            return null;

        return BuildChildStatus(entity, world.Get<Alive>(entity), childId);
    }

    public List<ChildStatusDto> BuildChildrenForGenos(ulong genosId)
    {
        var result = new List<ChildStatusDto>();
        if (world is null || economy is null ||
            !networkIds.TryGetEntity(new NetworkId(genosId), out var genos))
            return result;

        var workAge = economy.Life.Policy.WorkStartAge;
        world.Query(in new QueryDescription().WithAll<Alive, NetworkId>().WithNone<Dead>(),
            (Entity entity, ref Alive alive, ref NetworkId networkId) =>
            {
                if (alive.Age >= workAge)
                    return;

                var parents = relationshipIndex.ParentsOf(entity);
                var guardian = relationshipIndex.GuardiansOf(entity).FirstOrNull();
                if (!parents.Contains(genos) && guardian != genos)
                    return;

                result.Add(BuildChildStatus(entity, alive, networkId.Value));
            });

        result.Sort((a, b) => a.NetworkId.CompareTo(b.NetworkId));
        return result;
    }

    public ChildStatusDto BuildChildStatus(Entity entity, Alive alive, ulong networkId)
    {
        var parents = relationshipIndex.ParentsOf(entity);
        var guardian = relationshipIndex.GuardiansOf(entity).FirstOrNull();
        var household = economy!.Housing.HouseholdOf(entity);
        var householdId = household == Entity.Null ? 0 : GetNetworkId(world!, household);
        var enrolled = world!.Has<Enrollment>(entity) &&
                       !world.Get<Enrollment>(entity).IsUnenrolled;
        var unenrolled = world.Has<Enrollment>(entity) &&
                         world.Get<Enrollment>(entity).IsUnenrolled;
        var school = world.Has<Enrollment>(entity)
            ? world.Get<Enrollment>(entity).School
            : Entity.Null;
        var unit = household == Entity.Null ? Entity.Null : economy.Housing.UnitOf(household);
        var overcrowded = unit != Entity.Null && world.Has<HousingUnit>(unit) &&
                          world.Get<HousingUnit>(unit).IsOvercrowded;

        return new ChildStatusDto
        {
            NetworkId = networkId,
            Name = NameOf(entity),
            Age = alive.Age,
            ParentANetworkId = parents.Count > 0 ? NetworkIdOf(world, parents[0]) : null,
            ParentBNetworkId = parents.Count > 1 ? NetworkIdOf(world, parents[1]) : null,
            GuardianNetworkId = guardian == Entity.Null ? null : NetworkIdOf(world, guardian),
            HouseholdNetworkId = householdId,
            Household = householdId == 0 ? string.Empty : $"Household {householdId}",
            Enrolled = enrolled,
            Unenrolled = unenrolled,
            School = school == Entity.Null ? string.Empty : NameOf(school),
            Overcrowded = overcrowded,
            InStateCare = world.Has<StateCare>(entity),
            ChildCostsThisYear = 0m
        };
    }

    private static bool MatchesAgeBand(int age, string? ageBand)
    {
        if (string.IsNullOrWhiteSpace(ageBand))
            return true;

        return ageBand.Trim().ToLowerInvariant() switch
        {
            "infant" or "under-1" => age < 1,
            "toddler" or "1-4" => age is >= 1 and < 5,
            "school" or "5-12" => age is >= 5 and < 13,
            "teen" or "13-17" => age is >= 13 and < 18,
            _ => true
        };
    }

    public List<GuardianshipStatusDto> BuildGuardianships()
    {
        var result = new List<GuardianshipStatusDto>();
        if (world is null)
            return result;

        world.Query(in new QueryDescription().WithAll<Relationship, NetworkId>(),
            (Entity _, ref Relationship relationship, ref NetworkId __) =>
            {
                if (relationship.Kind != RelationshipKind.Guardian)
                    return;
                result.Add(new GuardianshipStatusDto
                {
                    GuardianNetworkId = NetworkIdOf(world, relationship.From),
                    GuardianName = NameOf(relationship.From),
                    ChildNetworkId = NetworkIdOf(world, relationship.To),
                    ChildName = NameOf(relationship.To),
                    Source = relationship.Source.ToString(),
                    SinceTick = relationship.SinceTick,
                    StateCare = false
                });
            });

        world.Query(in new QueryDescription().WithAll<StateCare, NetworkId>(),
            (Entity entity, ref StateCare care, ref NetworkId networkId) =>
            {
                result.Add(new GuardianshipStatusDto
                {
                    GuardianNetworkId = 0,
                    GuardianName = "State care",
                    ChildNetworkId = networkId.Value,
                    ChildName = NameOf(entity),
                    Source = "StateCare",
                    SinceTick = care.SinceTick,
                    StateCare = true
                });
            });

        result.Sort((a, b) => a.ChildNetworkId.CompareTo(b.ChildNetworkId));
        return result;
    }

    public FamilyGenosPage BuildFamilyGenoses(
        int take = 100,
        int skip = 0,
        string? stage = null,
        bool? partnered = null,
        bool? hasChildren = null,
        ulong? householdId = null,
        string? name = null)
    {
        var page = new FamilyGenosPage
        {
            Take = Math.Clamp(take, 1, 500),
            Skip = Math.Max(0, skip)
        };
        if (world is null || economy is null)
            return page;

        LifeStage? stageFilter = Enum.TryParse<LifeStage>(stage, true, out var parsedStage)
            ? parsedStage
            : null;
        var rows = new List<(ulong NetworkId, Entity Entity, Alive Alive, GenName Name, LifeStage Stage, Entity Household, ulong HouseholdId)>();
        world.Query(in new QueryDescription().WithAll<Alive, GenName, NetworkId>().WithNone<Dead>(),
            (Entity entity, ref Alive alive, ref GenName genosName, ref NetworkId networkId) =>
            {
                var stageValue = world.Has<Lifecycle>(entity)
                    ? world.Get<Lifecycle>(entity).Stage
                    : economy.Life.Policy.StageFor(alive.Age);
                if (stageFilter is { } required && stageValue != required)
                    return;
                if (!string.IsNullOrWhiteSpace(name) &&
                    !genosName.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
                    return;

                var isPaired = relationshipIndex.HasPartner(entity);
                if (partnered is not null && isPaired != partnered.Value)
                    return;

                var childCount = relationshipIndex.ChildrenOf(entity).Count;
                if (hasChildren is not null && (childCount > 0) != hasChildren.Value)
                    return;

                var household = economy.Housing.HouseholdOf(entity);
                var householdNetworkId = household == Entity.Null ? 0 : GetNetworkId(world, household);
                if (householdId is not null && householdNetworkId != householdId.Value)
                    return;

                rows.Add((networkId.Value, entity, alive, genosName, stageValue, household, householdNetworkId));
            });

        rows.Sort((a, b) => a.NetworkId.CompareTo(b.NetworkId));
        page.Total = rows.Count;
        page.Genoses = rows
            .Skip(page.Skip)
            .Take(page.Take)
            .Select(row => BuildFamilyGenosStatus(
                row.Entity, row.Alive, row.Name, row.NetworkId, row.Stage, row.Household, row.HouseholdId))
            .ToList();
        return page;
    }

    public FamilyGenosDetailStatus? BuildFamilyGenos(ulong genosId)
    {
        if (world is null || economy is null ||
            !networkIds.TryGetEntity(new NetworkId(genosId), out var entity) ||
            !world.IsAlive(entity) || !world.Has<Alive>(entity))
            return null;

        var alive = world.Get<Alive>(entity);
        var stageValue = world.Has<Lifecycle>(entity)
            ? world.Get<Lifecycle>(entity).Stage
            : economy.Life.Policy.StageFor(alive.Age);
        var household = economy.Housing.HouseholdOf(entity);
        var householdNetworkId = household == Entity.Null ? 0 : GetNetworkId(world, household);
        var name = world.Has<GenName>(entity) ? world.Get<GenName>(entity).Name : string.Empty;

        var relationships = new List<FamilyRelationshipStatus>();
        world.Query(in new QueryDescription().WithAll<Relationship, NetworkId>(),
            (Entity _, ref Relationship relationship, ref NetworkId relationshipId) =>
            {
                if (relationship.From != entity && relationship.To != entity)
                    return;
                relationships.Add(new FamilyRelationshipStatus
                {
                    NetworkId = relationshipId.Value,
                    FromGenosId = NetworkIdOf(world, relationship.From),
                    FromName = NameOf(relationship.From),
                    ToGenosId = NetworkIdOf(world, relationship.To),
                    ToName = NameOf(relationship.To),
                    Kind = relationship.Kind.ToString(),
                    Source = relationship.Source.ToString(),
                    SinceTick = relationship.SinceTick
                });
            });
        relationships.Sort((a, b) => a.NetworkId.CompareTo(b.NetworkId));

        var detail = new FamilyGenosDetailStatus
        {
            Genos = BuildFamilyGenosStatus(entity, alive, new GenName(name), genosId, stageValue, household, householdNetworkId),
            Relationships = relationships,
            Pregnancies = BuildPregnanciesForGenos(genosId),
            Children = BuildChildrenForGenos(genosId),
            Guardianships = BuildGuardianships()
                .Where(guardian => guardian.GuardianNetworkId == genosId || guardian.ChildNetworkId == genosId)
                .ToList()
        };

        detail.Household = householdNetworkId == 0
            ? null
            : BuildHouseholdCompositions().FirstOrDefault(household => household.NetworkId == householdNetworkId);
        return detail;
    }

    public FamilyGenosStatus BuildFamilyGenosStatus(
        Entity entity,
        Alive alive,
        GenName genosName,
        ulong networkId,
        LifeStage stage,
        Entity household,
        ulong householdNetworkId)
    {
        var partner = relationshipIndex.PartnersOf(entity).FirstOrNull();
        var guardian = relationshipIndex.GuardiansOf(entity).FirstOrNull();
        var parents = relationshipIndex.ParentsOf(entity);
        var children = relationshipIndex.ChildrenOf(entity);
        var isOrphan = alive.Age < economy!.Life.Policy.WorkStartAge &&
                       !world!.Has<StateCare>(entity) &&
                       !parents.Any(parent => world.IsAlive(parent) && !world.Has<Dead>(parent)) &&
                       !relationshipsAlive(guardian);

        var status = new FamilyGenosStatus
        {
            NetworkId = networkId,
            Name = genosName.Name,
            Age = alive.Age,
            Stage = stage.ToString(),
            Sex = world!.Has<Traits>(entity) ? world.Get<Traits>(entity).Sex.ToString() : string.Empty,
            HouseholdNetworkId = householdNetworkId,
            Household = householdNetworkId == 0 ? string.Empty : $"Household {householdNetworkId}",
            PartnerNetworkId = partner == Entity.Null ? null : NetworkIdOf(world, partner),
            PartnerName = partner == Entity.Null ? null : NameOf(partner),
            GuardianNetworkId = guardian == Entity.Null ? null : NetworkIdOf(world, guardian),
            IsPaired = partner != Entity.Null,
            HasChildren = children.Count > 0,
            IsOrphan = isOrphan,
            InStateCare = world.Has<StateCare>(entity),
            ParentCount = parents.Count,
            ChildCount = children.Count
        };

        if (world.Has<Traits>(entity))
        {
            var traits = world.Get<Traits>(entity);
            status.Traits =
            [
                new TraitValueStatus { Value = $"EyeColor={traits.EyeColor}", Count = 1 },
                new TraitValueStatus { Value = $"HairColor={traits.HairColor}", Count = 1 },
                new TraitValueStatus { Value = $"Handedness={traits.Handedness}", Count = 1 },
                new TraitValueStatus { Value = $"Morphotype={traits.Morphotype}", Count = 1 },
                new TraitValueStatus { Value = $"Aptitude={traits.Aptitude}", Count = 1 },
                new TraitValueStatus { Value = $"HeightPotential={traits.HeightPotential}", Count = 1 },
                new TraitValueStatus { Value = $"Sex={traits.Sex}", Count = 1 },
                new TraitValueStatus { Value = $"Temperament={traits.Temperament}", Count = 1 }
            ];
        }

        return status;

        bool relationshipsAlive(Entity candidate) =>
            candidate != Entity.Null && world!.IsAlive(candidate) && !world.Has<Dead>(candidate);
    }

    public FamilyRelationshipPage BuildFamilyRelationships(
        ulong? genosId = null,
        string? kind = null,
        string? source = null,
        int take = 100,
        int skip = 0)
    {
        var page = new FamilyRelationshipPage
        {
            Take = Math.Clamp(take, 1, 500),
            Skip = Math.Max(0, skip)
        };
        if (world is null)
            return page;

        RelationshipKind? kindFilter = Enum.TryParse<RelationshipKind>(kind, true, out var parsedKind)
            ? parsedKind
            : null;
        RelationshipSource? sourceFilter = Enum.TryParse<RelationshipSource>(source, true, out var parsedSource)
            ? parsedSource
            : null;

        var relationships = new List<(ulong NetworkId, FamilyRelationshipStatus Status)>();
        world.Query(in new QueryDescription().WithAll<Relationship, NetworkId>(),
            (Entity entity, ref Relationship relationship, ref NetworkId networkId) =>
            {
                if (kindFilter is not null && relationship.Kind != kindFilter.Value)
                    return;
                if (sourceFilter is not null && relationship.Source != sourceFilter.Value)
                    return;

                var fromId = NetworkIdOf(world, relationship.From);
                var toId = NetworkIdOf(world, relationship.To);
                if (genosId is not null && genosId.Value != fromId && genosId.Value != toId)
                    return;

                relationships.Add((networkId.Value, new FamilyRelationshipStatus
                {
                    NetworkId = networkId.Value,
                    FromGenosId = fromId,
                    FromName = NameOf(relationship.From),
                    ToGenosId = toId,
                    ToName = NameOf(relationship.To),
                    Kind = relationship.Kind.ToString(),
                    Source = relationship.Source.ToString(),
                    SinceTick = relationship.SinceTick
                }));
            });

        relationships.Sort((a, b) => a.NetworkId.CompareTo(b.NetworkId));
        page.Total = relationships.Count;
        page.Relationships = relationships
            .Skip(page.Skip)
            .Take(page.Take)
            .Select(pair => pair.Status)
            .ToList();
        return page;
    }

    public string NameOf(Entity entity) =>
        world is not null && world.IsAlive(entity) && world.Has<GenName>(entity)
            ? world.Get<GenName>(entity).Name
            : string.Empty;

    public AttractionExplanationStatus BuildAttractionExplanation(ulong genosId, ulong candidateId)
    {
        var result = new AttractionExplanationStatus
        {
            GenosId = genosId,
            CandidateId = candidateId
        };
        if (world is null || economy is null ||
            !networkIds.TryGetEntity(new NetworkId(genosId), out var first) ||
            !networkIds.TryGetEntity(new NetworkId(candidateId), out var second))
        {
            result.ReasonCode = "not-found";
            result.Reason = "One or both genoses do not exist.";
            return result;
        }

        var eligibility = EligibilityPolicy.Evaluate(
            world,
            relationshipIndex,
            first,
            second,
            relationshipOptions,
            (a, b) => relationshipCache.InCooldown(a, b, tick));
        result.Eligible = eligibility.Eligible;
        result.ReasonCode = eligibility.Code;
        result.Reason = eligibility.Reason;
        if (!eligibility.Eligible || !world.Has<Traits>(first) || !world.Has<Traits>(second))
            return result;

        var input = AttractionInputFactory.Create(
            world,
            economy,
            first,
            second,
            !relationshipIndex.HasPartner(first) && !relationshipCache.InCooldown(first, second, tick),
            !relationshipIndex.HasPartner(second) && !relationshipCache.InCooldown(first, second, tick));
        var score = AttractionScorer.Score(input, eligibility, relationshipOptions);
        result.Score = score.Score;
        result.Components = score.Components
            .Select(component => new AttractionComponentStatus
            {
                Name = component.Name,
                Points = component.Points,
                Max = component.Max
            })
            .ToList();
        return result;
    }
}
