using Arch.Core;
using Arch.Core.Extensions;
using Genelife.Api.Repositories;
using Genelife.Components.Company;
using Genelife.Components.Employment;
using Genelife.Components.Finance;
using Genelife.Components.Consumption;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Life;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Family;
using Genelife.Housing;
using Genelife.Life;
using Arch.Core;
using Genelife.Map;
using Genelife.Messages.Events;
using Genelife.Application.Systems;
using Genelife.Values;

namespace Genelife.Api.Services;

public sealed record PopulationGenerationResult(
    int Total,
    int Education,
    int Work,
    int Retirement,
    int Elderly,
    int Schools,
    int Employed,
    int Households,
    int Housed);

/// <summary>
/// Builds a playable-ageing population: schools, age pyramid, households,
/// housing stock, companies and direct hires. Used by the admin generator and
/// seeds. All work is deterministic from the supplied seed.
/// </summary>
public sealed class PopulationGenerator
{
    private readonly World world;
    private readonly NetworkIdRegistry networkIds;
    private readonly EconomyContext economy;
    private readonly EmploymentIndex employmentIndex;
    private readonly MapContext? map;
    private readonly RelationshipIndex relationshipIndex;
    private readonly RelationshipService relationshipService;
    private readonly RelationshipOptions relationshipOptions;
    private int companiesSkipped;
    private int seatsHeldForArrival;
    private int unitsHeldForArrival;
    private int worldSeed = 1;

    public PopulationGenerator(
        World world,
        NetworkIdRegistry networkIds,
        EconomyContext economy,
        EmploymentIndex employmentIndex,
        MapContext? map = null,
        RelationshipIndex? relationshipIndex = null,
        RelationshipService? relationshipService = null,
        RelationshipOptions? relationshipOptions = null)
    {
        this.world = world;
        this.networkIds = networkIds;
        this.economy = economy;
        this.employmentIndex = employmentIndex;
        this.map = map;
        this.relationshipIndex = relationshipIndex ?? new RelationshipIndex();
        this.relationshipService = relationshipService ?? new RelationshipService(world, this.relationshipIndex)
        {
            NetworkIdAllocator = entity => networkIds.Allocate(entity),
            NetworkIdRemover = entity => networkIds.Remove(entity)
        };
        this.relationshipOptions = relationshipOptions ?? RelationshipOptions.Default;
        this.relationshipIndex.NetworkIdResolver = entity =>
            world.Has<NetworkId>(entity) ? world.Get<NetworkId>(entity).Value : (ulong)entity.Id;
        this.relationshipOptions.Validate();
    }

    public PopulationGenerationResult Generate(
        int totalGenoses,
        int seed = 1,
        int? adults = null,
        int? children = null,
        long tick = 0)
    {
        if (totalGenoses <= 0)
            throw new ArgumentOutOfRangeException(nameof(totalGenoses), "Total genoses must be positive.");

        worldSeed = seed;
        var random = new Random(seed);
        if (!economy.Government.Balance.IsPositive)
        {
            var endowment = economy.Options.SeededGovernmentFundPerGenos * totalGenoses;
            if (endowment.IsPositive)
            {
                economy.Government.Balance = endowment;
                economy.Ledger.Record(
                    Guid.NewGuid(),
                    tick,
                    LedgerKind.CapitalInjected,
                    null,
                    EconomyAccountIds.Government,
                    endowment,
                    "population.government.seed");
            }
        }

        var pensionSeed = economy.Options.SeededPensionFundPerGenos * totalGenoses;
        if (!economy.Pension.Balance.IsPositive && pensionSeed.IsPositive &&
            economy.Government.Balance >= pensionSeed)
        {
            economy.Government.Balance -= pensionSeed;
            economy.Pension.Balance += pensionSeed;
            economy.Ledger.Record(
                Guid.NewGuid(),
                tick,
                LedgerKind.PensionContribution,
                EconomyAccountIds.Government,
                EconomyAccountIds.PensionFund,
                pensionSeed,
                "population.pension.seed");
        }

        var childCount = children ?? Math.Max(0, totalGenoses * 22 / 100);
        var adultCount = adults ?? Math.Max(0, totalGenoses - childCount);
        if (childCount + adultCount > totalGenoses)
            adultCount = Math.Max(0, totalGenoses - childCount);

        var retirementCount = adultCount * 20 / 100;
        var elderlyCount = adultCount * 10 / 100;
        var workCount = Math.Max(0, adultCount - retirementCount - elderlyCount);

        var schoolCount = EnsureSchools(childCount, tick);
        // GLF-83: homes FIRST, then companies. An office is placed against a home's anchor, so the order is
        // the whole rule — the previous order placed headquarters into empty space and housing wherever it
        // fitted, which is how a quarter of the town ended up with no walkable office at all.
        EnsureHousing(adultCount);
        var companyCount = EnsureCompanies(workCount, tick);

        var education = new List<Entity>();
        var workers = new List<Entity>();
        var retirees = new List<Entity>();
        var elders = new List<Entity>();

        for (var i = 0; i < childCount; i++)
        {
            var age = random.Next(economy.Life.Policy.SchoolStartAge, economy.Life.Policy.WorkStartAge);
            education.Add(CreateGenos($"Student {i + 1}", age, LifeStage.Education, random, tick,
                new Money(0), profile: ChildProfile(random)));
        }

        for (var i = 0; i < workCount; i++)
        {
            var age = random.Next(economy.Life.Policy.WorkStartAge, economy.Life.Policy.RetirementAge);
            workers.Add(CreateGenos($"Worker {i + 1}", age, LifeStage.Work, random, tick,
                Money.FromUnits(400 + random.Next(0, 200)), profile: AdultProfile(random), lookingForWork: true));
        }

        for (var i = 0; i < retirementCount; i++)
        {
            var age = random.Next(economy.Life.Policy.RetirementAge, economy.Life.Policy.ElderlyAge);
            retirees.Add(CreateGenos($"Retiree {i + 1}", age, LifeStage.Retirement, random, tick,
                Money.FromUnits(400 + random.Next(0, 400)), profile: AdultProfile(random), retired: true));
        }

        for (var i = 0; i < elderlyCount; i++)
        {
            var age = random.Next(economy.Life.Policy.ElderlyAge, Math.Min(96, economy.Life.Policy.MaxAge));
            elders.Add(CreateGenos($"Elder {i + 1}", age, LifeStage.Elderly, random, tick,
                Money.FromUnits(200 + random.Next(0, 400)), profile: AdultProfile(random), retired: true));
        }

        var adultEntities = workers.Concat(retirees).Concat(elders).ToList();
        var familyBuilder = new SeedFamilyBuilder(world, relationshipIndex, relationshipService, relationshipOptions);
        familyBuilder.BuildPairs(adultEntities, tick);

        var households = BuildHouseholds(
            workers, retirees, elders, education, familyBuilder, random, tick);
        var employed = DirectHire(workers, tick);
        var housed = CountHoused();

        economy.Life.Index.Rebuild(world);
        economy.Life.Immigration.TargetPopulation = economy.Life.Index.TotalLiving;
        economy.Housing.Rebuild(world);

        // GLF-67: the city's utility infrastructure is a property of the CITY, not of the calendar.
        // Until now water/electricity networks, building links and household meters were created by the
        // monthly UtilityConsumptionSystem, so a fresh world had none until the first month boundary — on
        // the product clock that is four real hours of un-metered households, and in a compressed test
        // clock it is none at all when the test ticks less than a month. Created here, at generation.
        BootstrapUtilities(tick);

        // GLF-86: the reserved pool exists from the moment the town does. TopUp marks the cheapest vacant
        // non-shelter units; it ADDS components, so it runs here — after every generation query has
        // finished — and never from inside an allocation pass (the GLF-67 crash class).
        unitsHeldForArrival = HousingReserve.TopUp(world, economy, tick);

        var issues = LifecycleInvariants.Verify(world, economy.Life.Policy);
        if (issues.Count > 0)
            throw new InvalidOperationException("Generated population failed lifecycle validation: " +
                                                string.Join("; ", issues));

        var result = new PopulationGenerationResult(
            economy.Life.Index.TotalLiving,
            education.Count,
            workCount,
            retirees.Count,
            elders.Count,
            schoolCount,
            employed,
            households,
            housed);

        economy.Emit(new PopulationGenerated(
            result.Total,
            result.Education,
            result.Work,
            result.Retirement,
            result.Elderly,
            result.Schools,
            tick));
        economy.Emit(new PopulationHealthCheck(
            "generator",
            "Pass",
            $"{result.Total} genoses, {companyCount} companies" +
            (companiesSkipped > 0 ? $" ({companiesSkipped} could not be sited and were skipped)" : string.Empty) +
            $", {result.Housed}/{result.Employed + result.Retirement + result.Elderly} adults housed" +
            // GLF-86: the RESERVE this world was created with, quoted so a gate's header states the pool it
            // saw instead of leaving the reader to infer it from a count that has since moved.
            $", arrival reserve: {unitsHeldForArrival} homes and {seatsHeldForArrival} seats held"));
        return result;
    }

    private Entity CreateGenos(
        string name,
        int age,
        LifeStage stage,
        Random random,
        long tick,
        Money cash,
        SkillProfile profile,
        bool lookingForWork = false,
        bool retired = false)
    {
        var entity = world.Create(
            new GenName(name),
            new Needs(),
            new CurrentAction(ActionType.Idle, 0f),
            new Alive(age),
            new Location(0f, 0f),
            new Wallet(cash),
            new ConsumptionState(),
            profile,
            new Health(HealthSystem.InitialForAge(age)),
            LifecycleFactory.Create(age, tick, economy.Clock, economy.Life.Policy, random.Next()));

        var networkId = networkIds.Allocate(entity);
        world.Add(entity, networkId);
        var traits = TraitsGenerator.Create(worldSeed, networkId.Value, TraitSource.Seed, economy.Genetics);
        world.Add(entity, traits);
        AptitudeSkills.ApplyStartingBonus(ref profile, traits.Aptitude);
        world.Get<SkillProfile>(entity) = profile;
        if (map is not null)
            MapSpawner.PlaceGenos(world, entity, map, networkId.Value);
        // P1c: the creation fact states the traits the genos was generated with (and the tick), because no
        // later fact carries Sex/Temperament/Aptitude/genes and the loader needs them off the document.
        economy.Emit(new GenosCreated(
            networkId.Value,
            name,
            age,
            TraitsPayload.From(traits, Genelife.Appearance.AppearanceDescriptor.CurrentVersion),
            tick));

        if (cash.IsPositive)
        {
            economy.Ledger.Record(
                Guid.NewGuid(),
                tick,
                LedgerKind.Grant,
                null,
                networkId.Value,
                cash,
                "population.seed");
        }

        if (lookingForWork)
        {
            var desired = economy.Life.Careers.SalaryForSkills(profile.Total);
            world.Add(entity, new JobSeeker(true, profile.ToMask(), desired));
            economy.Emit(new JobSearchStateChanged(
                networkId.Value, true, desired.Cents, "generated", tick));
        }

        if (retired)
        {
            var account = new PensionAccount
            {
                EmployeeContributions = Money.FromUnits(4_000 + random.Next(0, 6_000)),
                EmployerContributions = Money.FromUnits(4_000 + random.Next(0, 6_000)),
                ContributingCycles = random.Next(20, 45)
            };
            world.Add(entity, account);

            var pension = economy.Life.Pensions.ProjectedMonthlyPension(account, economy.Life.Policy);
            world.Add(entity, new RetirementIncome(
                pension,
                tick - economy.Clock.TicksPerYear * random.Next(0, 8),
                "statement"));
        }

        return entity;
    }

    private int BuildHouseholds(
        List<Entity> workers,
        List<Entity> retirees,
        List<Entity> elders,
        List<Entity> children,
        SeedFamilyBuilder familyBuilder,
        Random random,
        long tick)
    {
        var adults = workers.Concat(retirees).Concat(elders).ToList();
        var households = new List<Entity>();
        var allocator = new HousingAllocator(world, economy);

        foreach (var adult in adults)
        {
            var household = CreateHousehold(adult, tick);
            world.Add(adult, new HouseholdMember(household, HouseholdRole.Head));
            economy.Housing.AddMember(adult, household);
            allocator.TryAssignBest(household, tick);
            households.Add(household);
        }

        if (households.Count > 0)
        {
            foreach (var child in children)
                AssignChild(child, households, random, familyBuilder, tick);
        }

        return households.Count;
    }

    private Entity CreateHousehold(Entity head, long tick)
    {
        var household = world.Create(new Household
        {
            Head = head,
            Unit = Entity.Null,
            Tenure = Tenure.Renter,
            MoveInTick = tick,
            MemberCount = 1
        });
        var networkId = networkIds.Allocate(household);
        world.Add(household, networkId);
        // P1d: the formation fact. Until it was emitted here, a generated household existed only in the ECS
        // world and in the blob — nothing in the log said it had been formed, so a load could not build it.
        economy.Emit(new HouseholdFormed(networkId.Value, NetworkIdOf(head), tick));
        return household;
    }

    private void AssignChild(
        Entity child,
        IReadOnlyList<Entity> households,
        Random random,
        SeedFamilyBuilder familyBuilder,
        long tick)
    {
        var target = households[random.Next(households.Count)];

        world.Add(child, new HouseholdMember(target, HouseholdRole.Child));
        economy.Housing.AddMember(child, target);
        economy.Emit(new HouseholdMemberJoined(
            NetworkIdOf(target),
            NetworkIdOf(child),
            HouseholdRole.Child.ToString(),
            tick));

        var parentSet = new HashSet<Entity>();
        foreach (var member in economy.Housing.GetMembers(target))
        {
            if (member == child || !world.IsAlive(member) || !world.Has<Alive>(member))
                continue;
            parentSet.Add(member);
            foreach (var partner in relationshipIndex.PartnersOf(member))
                parentSet.Add(partner);
        }

        var parents = parentSet
            .Where(parent => world.IsAlive(parent))
            .OrderBy(NetworkIdOf)
            .ThenBy(parent => parent.Id)
            .ToList();
        familyBuilder.CreateParentEdges(child, parents, tick);
    }



    private ulong NetworkIdOf(Entity entity) =>
        world.Has<NetworkId>(entity) ? world.Get<NetworkId>(entity).Value : (ulong)entity.Id;

    private int DirectHire(List<Entity> workers, long tick)
    {
        var postings = new List<Entity>();
        world.Query(in new QueryDescription().WithAll<JobPosting>(),
            (Entity entity, ref JobPosting _) => postings.Add(entity));

        // One pass over the seats, not one pass per posting. The previous shape ran
        // `world.Query(OpenPosition)` inside the posting loop — O(postings x seats) — and the
        // query callback compared `seat.Posting` against one posting each time. Seats are
        // appended per posting in the order the world yields them, so the queue a posting gets
        // is the same sequence the per-posting query produced, and the hiring order does not move.
        var seatsByPosting = new Dictionary<Entity, Queue<Entity>>();
        world.Query(in new QueryDescription().WithAll<OpenPosition>(),
            (Entity entity, ref OpenPosition seat) =>
            {
                if (!seatsByPosting.TryGetValue(seat.Posting, out var queue))
                {
                    queue = new Queue<Entity>();
                    seatsByPosting[seat.Posting] = queue;
                }

                queue.Enqueue(entity);
            });

        // And one queue of workers, filled once in list order, instead of `workers.ToList()` plus
        // a `List.Remove` (an O(n) scan, and a copy of the whole list) per posting.

        // GLF-86 — THE SEAT RESERVE, and it is a subtraction from what the town's own population takes:
        // the PO ruled N seats a player arrival can be hired into, "never consumed by the town's
        // population". The generator sizes seats at workers x (1 - unemployment) and this method used to
        // fill every one, so a life enrolling afterwards was honestly unemployed with 130 adverts and
        // openings=0 (GLF-92's witness). The seats are still CREATED (they are real OpenPosition entities,
        // so `openings` counts them); what stops here is hiring the town's own population into all of them.
        var reserve = Math.Max(0, economy.Options.PlayerArrivalReserveSeats);
        var hireBudget = Math.Max(0, workers.Count - reserve);
        var workerQueue = new Queue<Entity>(workers);

        var hired = 0;
        foreach (var postingEntity in postings)
        {
            if (!world.IsAlive(postingEntity) || !world.Has<JobPosting>(postingEntity))
                continue;

            var posting = world.Get<JobPosting>(postingEntity);
            var seats = seatsByPosting.TryGetValue(postingEntity, out var queued) ? queued : new Queue<Entity>();

            while (seats.Count > 0 && hired < hireBudget && workerQueue.Count > 0)
            {
                var worker = workerQueue.Dequeue();
                if (!world.IsAlive(worker) || world.Has<Employee>(worker))
                    continue;

                world.Add(worker, new Employee(
                    posting.Company,
                    posting.Office,
                    posting.Position,
                    posting.SalaryPerCycle)
                {
                    HiredAtTick = tick
                });
                world.Add(worker, new EmploymentRecord(tick));
                world.Add(worker, new WorkSchedule(posting.Office));
                if (world.Has<JobSeeker>(worker))
                {
                    world.Remove<JobSeeker>(worker);
                    economy.Emit(new JobSearchStateChanged(
                        LifeSystemHelpers.NetworkIdOf(world, worker), false, 0, "pre-hired", tick));
                }

                employmentIndex.Add(posting.Company, worker);
                OfficeSeatAccounting.RefreshUsedSeats(world, posting.Office);

                var seat = seats.Dequeue();
                if (world.IsAlive(seat))
                    world.Destroy(seat);
                hired++;
            }

            var before = posting.OpenSeats;
            posting.OpenSeats = seats.Count;
            posting.IsClosed = seats.Count == 0;
            world.Get<JobPosting>(postingEntity) = posting;

            // P1g: this pass fills the town's seats by destroying the seat entities, so the posting's open-seat
            // count falls here and nowhere else — and the count is a fold of seat movements, so it has to say so.
            if (before > posting.OpenSeats)
            {
                economy.Emit(new JobSeatReleased(
                    world.Has<NetworkId>(postingEntity) ? world.Get<NetworkId>(postingEntity).Value : 0UL,
                    before - posting.OpenSeats,
                    posting.TotalSeats));
            }
        }

        HoldSpareSeats(reserve);

        return hired;
    }

    /// <summary>
    /// Mark the seats this pass deliberately left unfilled as the arrival reserve (GLF-86).
    ///
    /// <para><b>Outside any query.</b> This ADDS a component, so it runs after the posting loop has
    /// finished — never from inside a <c>world.Query</c> callback (the structural-change-mid-iteration crash
    /// class GLF-67 was bitten by).</para>
    ///
    /// <para><b>Which seats, and why that order.</b> The highest posting network id first, then the highest
    /// seat entity id: deterministic (no RNG, no wall clock, so two runs of the same world reserve the same
    /// seats) and it leaves the town's earliest offices fully staffed, which keeps the seed's own first-day
    /// behaviour — the businesses that were already working — unchanged by this reserve.</para>
    /// </summary>
    private void HoldSpareSeats(int reserve)
    {
        if (reserve <= 0)
            return;

        var spare = new List<(ulong PostingId, Entity Seat)>();
        world.Query(in new QueryDescription().WithAll<OpenPosition>(),
            (Entity entity, ref OpenPosition seat) =>
            {
                if (world.Has<Components.Employment.HeldForArrival>(entity))
                    return;
                if (!world.TryGet<Components.Gen.NetworkId>(seat.Posting, out var postingId))
                    return;
                spare.Add((postingId.Value, entity));
            });

        spare.Sort((a, b) =>
        {
            var byPosting = b.PostingId.CompareTo(a.PostingId);
            return byPosting != 0 ? byPosting : b.Seat.Id.CompareTo(a.Seat.Id);
        });

        var marked = 0;
        foreach (var (_, seat) in spare)
        {
            if (marked >= reserve)
                break;
            world.Add(seat, new Components.Employment.HeldForArrival());
            marked++;
        }
        seatsHeldForArrival = marked;
    }

    private int EnsureSchools(int childCount, long tick)
    {
        var existing = 0;
        world.Query(in new QueryDescription().WithAll<School>(), (ref School _) => existing++);
        if (existing > 0)
            return existing;

        var capacity = Math.Max(27, childCount + 5);
        CreateSchool(
            "Central Primary",
            "Central",
            capacity,
            Skill.Programming,
            Money.FromUnits(50),
            tick);
        CreateSchool(
            "Central Arts",
            "Central",
            Math.Max(22, childCount / 2 + 5),
            Skill.Art,
            Money.FromUnits(50),
            tick);
        return 2;
    }

    private Entity CreateSchool(
        string name,
        string district,
        int capacity,
        Skill emphasis,
        Money monthlyCost,
        long tick)
    {
        var entity = world.Create(new School(
            name,
            district,
            capacity,
            0.6f + (emphasis == Skill.Programming ? 0.1f : 0.05f),
            emphasis,
            monthlyCost));
        var id = networkIds.Allocate(entity);
        world.Add(entity, id);
        if (map is not null)
        {
            var placement = map.Placement.TryPlace(
                entity,
                id,
                BuildingKind.School,
                BuildingFootprints.ForSchool(capacity),
                district);
            if (!placement.Success)
                throw new InvalidOperationException(
                    $"Unable to place school '{name}': {placement.Error} {placement.Message}");
        }
        return entity;
    }

    private static readonly string[] CompanyNames =
    {
        "Northwind", "Bluebird", "Cedar", "Harbor", "Summit", "Prairie", "Atlas",
        "Beacon", "Copper", "Delta", "Ember", "Falcon", "Granite", "Hollow",
        "Iron", "Juniper", "Keystone", "Lumen", "Maple", "Nimbus"
    };

    /// <summary>
    /// The anchors of the homes that exist, in creation order, so an office can be placed inside a housing
    /// district (GLF-83). Empty when the world has no map or no homes yet.
    /// </summary>
    private List<TileCoord> HomeAnchors()
    {
        var anchors = new List<TileCoord>();
        if (map is null)
            return anchors;

        // Collected first: the query only reads, but the list keeps the ordering explicit.
        var properties = new List<Entity>();
        world.Query(in new QueryDescription().WithAll<HousingUnit>(),
            (ref HousingUnit unit) => properties.Add(unit.Property));
        properties.Sort((a, b) => a.Id.CompareTo(b.Id));
        foreach (var property in properties)
        {
            if (property == Entity.Null || !world.IsAlive(property) || !world.Has<Placement>(property))
                continue;
            anchors.Add(world.Get<Placement>(property).Anchor);
        }
        return anchors;
    }

    private int EnsureCompanies(int workCount, long tick)
    {
        var existing = 0;
        world.Query(in new QueryDescription().WithAll<CompanyName>(), (ref CompanyName _) => existing++);
        if (existing > 0)
            return existing;

        var employmentShare = Math.Clamp(1m - economy.Options.SeedUnemploymentRate, 0.5m, 1m);
        var seats = (int)Math.Round(workCount * (double)employmentShare);
        if (seats <= 0)
            return 0;

        const int maxSeatsPerCompany = 10;
        const int minSeatsPerCompany = 4;
        var companyCount = Math.Max(1, (int)Math.Ceiling(seats / (double)maxSeatsPerCompany));
        if (seats / companyCount < minSeatsPerCompany)
            companyCount = Math.Max(1, seats / minSeatsPerCompany);

        companiesSkipped = 0;
        var companyRepository = new CompanyRepository(world, employmentIndex, networkIds, economy, map: map);
        // GLF-83 colocation: an office is placed against a home anchor, cycling through them so the seats are
        // spread across the districts people actually live in rather than drawn into one corner.
        var homeAnchors = HomeAnchors();
        var postingRepository = new JobPostingRepository(world, networkIds, economy);
        var skills = new[] { Skill.Sales, Skill.Programming, Skill.Engineering };
        var baseSeats = seats / companyCount;
        var remainder = seats % companyCount;

        for (var i = 0; i < companyCount; i++)
        {
            var companySeats = baseSeats + (i < remainder ? 1 : 0);
            if (companySeats <= 0)
                continue;

            var companyName = i < CompanyNames.Length
                ? CompanyNames[i]
                : $"{CompanyNames[i % CompanyNames.Length]} {i / CompanyNames.Length + 1}";
            NetworkId companyId;
            Entity office;
            try
            {
                companyId = companyRepository.Add(
                    companyName,
                    out office,
                    capital: economy.Options.SeededCompanyCapital,
                    headquartersNear: homeAnchors.Count == 0
                        ? null
                        // GLF-83: a STRIDE, not a modulo. `i % count` walks the first `companyCount`
                        // anchors — and homeAnchors is in creation order, so every office would land in
                        // whichever districts were built first while the last ones stayed unreachable.
                        // Uniform sampling end to end is deterministic (no randomness) and id-ordered.
                        : homeAnchors[(int)((long)i * homeAnchors.Count / companyCount)]);
            }
            catch (InvalidOperationException)
            {
                // GLF-83: a company that cannot be sited must not end the loop. `break` here turned one bad
                // lot into a town with a single company — no postings, no seats, and an invariant that reads
                // worse while the diff looks like a colocation fix. Skip it, count it, keep the rest.
                companiesSkipped++;
                continue;
            }
            // P1g: the opening balance the company was seeded with. `CompanyRepository.Add` records the capital as a
            // ledger leg, but it does so before this fact exists, so the creation states the balance the fold starts
            // from; every later movement is a ledger leg.
            economy.Emit(new CompanyCreated(
                companyId.Value,
                companyName,
                economy.Options.SeededCompanyCapital.Cents,
                tick));
            if (!networkIds.TryGetEntity(companyId, out var company))
                continue;
            if (world.Has<CompanyAccount>(company))
            {
                ref var account = ref world.Get<CompanyAccount>(company);
                account.State = CompanySolvency.Healthy;
            }

            // The office is the one CompanyRepository.Add just created and handed back: one lookup,
            // not a query over every office in the world for each company.
            if (office == Entity.Null)
                continue;

            var officeNetworkId = world.Get<NetworkId>(office);
            postingRepository.Open(
                companyId,
                officeNetworkId,
                i % 2 == 0 ? "Sales Associate" : "Engineer",
                Money.FromUnits(900 + (i % 2) * 150),
                skills[i % skills.Length],
                companySeats,
                tick);
        }

        return companyCount;
    }

    /// <summary>
    /// Create the city's utility networks, building links and household meters at generation time (GLF-67).
    /// Idempotent: the monthly consumption pass re-ensures them, and an existing network is left alone.
    /// </summary>
    private void BootstrapUtilities(long tick)
    {
        var utilities = new Genelife.Consumption.UtilityNetworkService(
            world,
            economy,
            entity => networkIds.AllocateInfrastructure(entity));
        utilities.EnsureNetworks();
        utilities.EnsureBuildingLinks();

        // Collected first: adding a component inside a query iteration is the write-during-iteration
        // defect this same card removed from the work schedule.
        var households = new List<Entity>();
        world.Query(in new QueryDescription().WithAll<Household>(),
            (Entity entity, ref Household _) => households.Add(entity));
        foreach (var household in households)
        {
            if (!world.IsAlive(household) || world.Has<HouseholdMeter>(household))
                continue;
            world.Add(household, new HouseholdMeter
            {
                WaterLevel = ServiceLevel.Full,
                ElectricityLevel = ServiceLevel.Full
            });

            // P1e: the meter document is created by its first reading, and a generated world must have one per
            // household from tick 0 — the state the meter starts in is exactly this reading (no usage, full
            // service). The monthly pass overwrites it at the first month boundary.
            if (world.Has<NetworkId>(household))
                economy.Emit(new UtilityMeterRead(
                    world.Get<NetworkId>(household).Value,
                    0,
                    0,
                    ServiceLevel.Full.ToString(),
                    ServiceLevel.Full.ToString(),
                    tick,
                    tick));
        }

        // Store stock is the same shape (GLF-67): the grocery shelves used to be filled by a clock-driven
        // pass, so a world less than one month old had shops with nothing on them. Shelves are a property
        // of the shop, filled when the shop exists.
        var grocery = new Genelife.Consumption.GroceryStoreService(
            world,
            economy,
            entity => networkIds.AllocateInfrastructure(entity));
        var offices = new List<Entity>();
        world.Query(in new QueryDescription().WithAll<Office>(),
            (Entity entity, ref Office _) => offices.Add(entity));
        foreach (var office in offices)
            grocery.EnsureInventory(office, 0);
    }

    private void EnsureHousing(int householdCount)
    {
        var landlords = CompanyLandlords();
        var targetUnits = (int)Math.Ceiling(
            householdCount * (1d + (double)economy.HousingOptions.SeedVacancyRate));
        var total = 0;
        world.Query(in new QueryDescription().WithAll<Property>(), (ref Property _) => total++);

        if (total == 0)
        {
            var shelter = Math.Min(6, targetUnits / 8);
            var luxury = Math.Min(3, targetUnits / 20);
            var comfortable = Math.Min(12, Math.Max(0, (targetUnits - shelter - luxury) / 3));
            var basic = Math.Max(0, targetUnits - shelter - luxury - comfortable);

            if (basic > 0)
                AddBasicUnits(basic, landlords);
            if (comfortable > 0)
                HousingBootstrap.CreateProperty(
                    world, economy, "Central", HousingTier.Comfortable,
                    comfortable, 0.8f, 0.65f, 0, map: map);
            if (luxury > 0)
                HousingBootstrap.CreateProperty(
                    world, economy, "Central", HousingTier.Luxury,
                    luxury, 0.95f, 0.8f, 0, map: map);
            if (shelter > 0)
                HousingBootstrap.CreateShelter(world, economy, "Central", shelter, 0, map);
        }

        var units = 0;
        world.Query(in new QueryDescription().WithAll<HousingUnit>(), (ref HousingUnit _) => units++);
        if (units < targetUnits)
            AddBasicUnits(targetUnits - units, landlords);
    }

    private void AddBasicUnits(int toAdd, IReadOnlyList<Entity> landlords)
    {
        if (toAdd <= 0)
            return;

        if (landlords.Count > 0)
        {
            HousingBootstrap.CreateDistributedProperty(
                world, economy, "Central", HousingTier.Basic, toAdd,
                landlords, 0.6f, 0.5f, 0, map: map);
        }
        else
        {
            HousingBootstrap.CreateProperty(
                world, economy, "Central", HousingTier.Basic, toAdd,
                0.6f, 0.5f, 0, map: map);
        }
    }

    private List<Entity> CompanyLandlords()
    {
        var companies = new List<Entity>();
        world.Query(in new QueryDescription().WithAll<CompanyName, NetworkId>(),
            (Entity entity, ref CompanyName _, ref NetworkId _) => companies.Add(entity));
        companies.Sort((a, b) =>
        {
            var hasA = networkIds.TryGetNetworkId(a, out var idA);
            var hasB = networkIds.TryGetNetworkId(b, out var idB);
            if (hasA && hasB)
                return idA.Value.CompareTo(idB.Value);
            return a.Id.CompareTo(b.Id);
        });
        return companies;
    }

    private static SkillProfile ChildProfile(Random random)
    {
        var profile = new SkillProfile();
        profile.Add(SkillProfile.Families[random.Next(SkillProfile.Families.Length)], 0.18f);
        profile.Add(SkillProfile.Families[random.Next(SkillProfile.Families.Length)], 0.12f);
        return profile;
    }

    private static SkillProfile AdultProfile(Random random) =>
        SkillProfile.FromMask(SkillProfile.Families[random.Next(SkillProfile.Families.Length)], 0.4f + (float)random.NextDouble() * 0.3f);

    private int CountHoused()
    {
        var count = 0;
        foreach (var (genos, household) in economy.Housing.HouseholdByGenos)
        {
            if (!world.IsAlive(genos) || !world.Has<Alive>(genos) || world.Get<Alive>(genos).Age < economy.Life.Policy.WorkStartAge)
                continue;
            if (economy.Housing.UnitOf(household) != Entity.Null)
                count++;
        }
        return count;
    }
}
