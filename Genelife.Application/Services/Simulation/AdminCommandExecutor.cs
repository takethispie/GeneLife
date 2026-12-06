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
/// The AdminCommand interpreter: one command, applied to the world, with the entity
/// resolution and event emission the family/map commands need. The engine's drain loop
/// owns the queue and takes the write lock around each call.
/// <para>
/// Assumes the caller holds the engine lock: every member is invoked from a
/// <c>SimulationEngine</c> lock scope, and this class never takes the lock itself.
/// </para>
/// </summary>
internal sealed class AdminCommandExecutor
{
    private readonly SimulationEngine engine;

    public AdminCommandExecutor(SimulationEngine engine) => this.engine = engine;

    private World? world => engine.WorldUnlocked;
    private EconomyContext? economy => engine.EconomyUnlocked;
    private long tick => engine.TickUnlocked;
    private SimulationClock clock => engine.ClockState;
    private NetworkIdRegistry networkIds => engine.NetworkIdsUnlocked;
    private PlayerRegistry playerRegistry => engine.PlayerRegistryUnlocked;
    private SystemRegistry? systems => engine.SystemsUnlocked;
    private MapContext? mapContext => engine.MapContextUnlocked;
    private RelationshipIndex relationshipIndex => engine.RelationshipIndexUnlocked;
    private TrustService? trustService => engine.TrustServiceUnlocked;
    private MovementIndex? movementIndex => engine.MovementIndexUnlocked;
    private RelationshipService? relationshipService => engine.RelationshipServiceUnlocked;
    private RelationshipOptions relationshipOptions => engine.RelationshipOptionsUnlocked;
    private ReproductionOptions reproductionOptions => engine.ReproductionOptionsSeam;
    private PregnancyService? pregnancyService => engine.PregnancyServiceUnlocked;
    private GuardianshipService? guardianshipService => engine.GuardianshipServiceUnlocked;
    private NewbornFactory? newbornFactory => engine.NewbornFactoryUnlocked;

    private static ulong NetworkIdOf(World world, Entity entity) => SimulationEngine.NetworkIdOf(world, entity);
    private PopulationGenerationResult GeneratePopulation(int totalGenoses, int seed, int? adults, int? children) => engine.GeneratePopulation(totalGenoses, seed, adults, children);
    private EmploymentIndex? employmentIndex => engine.EmploymentIndexUnlocked;
    private bool isRunning => engine.IsRunningUnlocked;

    private void Emit(object @event) => engine.Emit(@event);
    private static ulong GetNetworkId(World world, Entity entity) => SimulationEngine.GetNetworkId(world, entity);

    public object? ExecuteAdminCommand(World world, AdminCommand command)
    {
        var tick = this.tick;
        switch (command)
        {
            case CreateGenosCommand createGenos:
            {
                var repository = new GenosRepository(world, networkIds, economy, mapContext);
                var networkId = repository.Add(createGenos.Name, createGenos.Age).Value;
                Emit(new GenosCreated(networkId, createGenos.Name, createGenos.Age));
                return networkId;
            }
            case CreateCompanyCommand createCompany:
            {
                var repository = new CompanyRepository(
                    world,
                    employmentIndex!,
                    networkIds,
                    economy,
                    map: mapContext);
                var networkId = repository.Add(createCompany.Name).Value;
                Emit(new CompanyCreated(networkId, createCompany.Name));
                return networkId;
            }
            case DeleteGenosCommand deleteGenos:
            {
                var repository = new GenosRepository(world, networkIds, economy, mapContext);
                return repository.Delete(deleteGenos.GenosNetworkId);
            }
            case SetGenosActionCommand setAction:
            {
                var repository = new GenosRepository(world, networkIds, economy, mapContext);
                repository.SetAction(setAction.GenosNetworkId, setAction.ActionType);
                return true;
            }
            case PlaceBuildingCommand place:
            {
                if (mapContext is null)
                    throw new InvalidOperationException("Map is not initialized.");
                if (!networkIds.TryGetEntity(new NetworkId(place.BuildingId), out var building) ||
                    !world.IsAlive(building))
                    throw new InvalidOperationException("Building not found.");
                if (world.Has<Placement>(building))
                    throw new InvalidOperationException("Building already has a placement.");

                BuildingKind kind;
                string district;
                if (world.Has<Property>(building))
                {
                    var property = world.Get<Property>(building);
                    kind = property.IsShelter ? BuildingKind.Civic : BuildingKind.Residential;
                    district = property.District;
                }
                else if (world.Has<Office>(building))
                {
                    kind = BuildingKind.Office;
                    district = "Central";
                }
                else if (world.Has<School>(building))
                {
                    kind = BuildingKind.School;
                    district = world.Get<School>(building).District;
                }
                else
                {
                    throw new InvalidOperationException("Entity is not a placeable building.");
                }

                var footprint = new Footprint(place.Width, place.Height);
                var result = mapContext.Placement.TryPlace(
                    building,
                    new NetworkId(place.BuildingId),
                    kind,
                    footprint,
                    district,
                    new TileCoord(place.X, place.Y),
                    new TileCoord(place.EntryX, place.EntryY));
                if (!result.Success)
                    throw new InvalidOperationException($"{result.Error}: {result.Message}");

                return new
                {
                    buildingId = place.BuildingId,
                    placement = new
                    {
                        x = result.Placement.Anchor.X,
                        y = result.Placement.Anchor.Y,
                        width = result.Placement.Footprint.Width,
                        height = result.Placement.Footprint.Height,
                        entryX = result.Placement.Entry.X,
                        entryY = result.Placement.Entry.Y
                    }
                };
            }

            case RelocateBuildingCommand relocate:
            {
                if (mapContext is null)
                    throw new InvalidOperationException("Map is not initialized.");
                if (!networkIds.TryGetEntity(new NetworkId(relocate.BuildingId), out var building) ||
                    !world.IsAlive(building))
                    throw new InvalidOperationException("Building not found.");

                var service = new BuildingRelocationService(world, mapContext, movementIndex);
                var result = service.TryRelocate(
                    relocate.BuildingId, relocate.X, relocate.Y, relocate.EntryX, relocate.EntryY);
                if (!result.Success || result.Plan is null)
                    throw new InvalidOperationException($"{result.Error}: {result.Message}");

                var plan = result.Plan;
                economy?.Emit(new BuildingRelocated(
                    mapContext.Options.MapId,
                    mapContext.Version,
                    relocate.BuildingId,
                    plan.Previous.Anchor.X,
                    plan.Previous.Anchor.Y,
                    plan.Proposed.Anchor.X,
                    plan.Proposed.Anchor.Y,
                    plan.Proposed.Footprint.Width,
                    plan.Proposed.Footprint.Height,
                    plan.Proposed.Entry.X,
                    plan.Proposed.Entry.Y,
                    tick));

                return new
                {
                    buildingId = relocate.BuildingId,
                    relocated = true,
                    placement = new
                    {
                        x = plan.Proposed.Anchor.X,
                        y = plan.Proposed.Anchor.Y,
                        width = plan.Proposed.Footprint.Width,
                        height = plan.Proposed.Footprint.Height,
                        entryX = plan.Proposed.Entry.X,
                        entryY = plan.Proposed.Entry.Y
                    },
                    residents = plan.Residents.Count,
                    employees = plan.Employees.Count,
                    students = plan.Students.Count
                };
            }

            case CreateSchoolCommand createSchool:
            {
                var repository = new SchoolRepository(world, networkIds, economy, mapContext);
                var id = repository.Add(
                    createSchool.Name,
                    createSchool.District,
                    createSchool.Capacity,
                    createSchool.Quality,
                    createSchool.Emphasis,
                    createSchool.MonthlyCost,
                    createSchool.OwnerId ?? 0);
                return new { schoolId = id.Value };
            }

            case UpdateSchoolCommand updateSchool:
            {
                var repository = new SchoolRepository(world, networkIds, economy, mapContext);
                if (!repository.Update(
                        new NetworkId(updateSchool.SchoolId),
                        updateSchool.Name,
                        updateSchool.Capacity,
                        updateSchool.Quality,
                        updateSchool.Emphasis,
                        updateSchool.MonthlyCost))
                    throw new InvalidOperationException("School not found.");
                return new { schoolId = updateSchool.SchoolId };
            }

            case ForceStageCommand force:
            {
                var progression = new StageProgressionSystem(world, economy!);
                if (!progression.ForceStage(force.GenosId, force.Stage, tick))
                    throw new InvalidOperationException("Genos not found.");
                progression.Update(tick, clock);
                return new { genosId = force.GenosId, stage = force.Stage.ToString() };
            }

            case GraduateGenosCommand graduate:
            {
                var progression = new StageProgressionSystem(world, economy!);
                if (!progression.ForceStage(graduate.GenosId, LifeStage.Work, tick))
                    throw new InvalidOperationException("Genos not found.");
                progression.Update(tick, clock);
                return new { genosId = graduate.GenosId, stage = LifeStage.Work.ToString() };
            }

            case RetireGenosCommand retire:
            {
                var progression = new StageProgressionSystem(world, economy!);
                if (!progression.ForceStage(retire.GenosId, LifeStage.Retirement, tick))
                    throw new InvalidOperationException("Genos not found.");
                progression.Update(tick, clock);
                return new { genosId = retire.GenosId, stage = LifeStage.Retirement.ToString() };
            }

            case GrantCareCommand care:
            {
                if (!networkIds.TryGetEntity(new NetworkId(care.GenosId), out var entity) ||
                    !world.IsAlive(entity) || world.Has<Dead>(entity))
                    throw new InvalidOperationException("Genos not found.");

                if (!world.Has<Health>(entity))
                    world.Add(entity, new Health(50f));

                var health = world.Get<Health>(entity);
                var before = health.Value;
                health.Value = Math.Clamp(health.Value + Math.Max(1f, care.HealthGain), 0f, 100f);
                health.LastCareTick = tick;
                world.Get<Health>(entity) = health;

                var cost = Money.FromUnits(25m);
                var shortfall = Money.Zero;
                if (economy.Housing.HouseholdByGenos.TryGetValue(entity, out var household))
                {
                    var finance = new HouseholdFinanceService(world, economy);
                    finance.TryDebit(household, cost, LedgerKind.MedicalCare, tick, null,
                        "medical.care", out shortfall);
                }
                else if (world.Has<Wallet>(entity))
                {
                    ref var wallet = ref world.Get<Wallet>(entity);
                    var paid = wallet.Balance.Min(cost);
                    wallet.Balance -= paid;
                    shortfall = cost - paid;
                }
                else
                {
                    shortfall = cost;
                }

                if (shortfall.IsPositive && economy.Government.Balance >= shortfall)
                {
                    economy.Government.Balance -= shortfall;
                    economy.Ledger.Record(Guid.NewGuid(), tick, LedgerKind.MedicalCare,
                        EconomyAccountIds.Government, care.GenosId, shortfall, "medical.care");
                }

                economy.Emit(new MedicalCarePurchased(care.GenosId, cost.Cents, tick));
                economy.Emit(new HealthRestored(care.GenosId, health.Value, tick));
                return new { genosId = care.GenosId, healthBefore = before, healthAfter = health.Value };
            }

            case GeneratePopulationCommand generate:
            {
                return GeneratePopulation(
                    generate.TotalGenoses,
                    generate.Seed,
                    generate.Adults,
                    generate.Children);
            }

            case SetPopulationTargetCommand target:
            {
                economy.Life.Immigration.TargetPopulation = Math.Max(0, target.TargetPopulation);
                economy.Life.Immigration.Enabled = target.Enabled;
                return new
                {
                    targetPopulation = economy.Life.Immigration.TargetPopulation,
                    enabled = economy.Life.Immigration.Enabled
                };
            }

            case PromoteGenosCommand promote:
            {
                if (!networkIds.TryGetEntity(new NetworkId(promote.GenosId), out var entity) ||
                    !world.IsAlive(entity) || !world.Has<Employee>(entity))
                    throw new InvalidOperationException("Employee not found.");

                var employee = world.Get<Employee>(entity);
                if (employee.Seniority >= Seniority.Director)
                    throw new InvalidOperationException("Employee is already at the top band.");
                var from = employee.Seniority;
                employee.Seniority = economy.Life.Careers.Next(from);
                employee.SalaryPerCycle = employee.SalaryPerCycle
                    .Multiply(1m + economy.Life.Careers.PromotionRaise)
                    .Min(economy.Life.Careers.MaximumSalary);
                world.Get<Employee>(entity) = employee;
                if (world.Has<EmploymentRecord>(entity))
                {
                    var record = world.Get<EmploymentRecord>(entity);
                    record.HighPerformanceMonths = 0;
                    world.Get<EmploymentRecord>(entity) = record;
                }
                economy.Emit(new PromotionGranted(
                    promote.GenosId,
                    from.ToString(),
                    employee.Seniority.ToString(),
                    employee.SalaryPerCycle.Cents,
                    tick));
                return new
                {
                    genosId = promote.GenosId,
                    seniority = employee.Seniority.ToString(),
                    salary = employee.SalaryPerCycle.Cents
                };
            }

            case SetBenefitEligibilityCommand eligibility:
            {
                if (!networkIds.TryGetEntity(new NetworkId(eligibility.GenosId), out var entity) ||
                    !world.IsAlive(entity))
                    throw new InvalidOperationException("Genos not found.");

                if (world.Has<UnemploymentRecord>(entity))
                {
                    var record = world.Get<UnemploymentRecord>(entity);
                    record.Eligible = eligibility.Eligible;
                    if (!eligibility.Eligible)
                        record.BenefitPerCycle = Money.Zero;
                    world.Get<UnemploymentRecord>(entity) = record;
                }
                else if (eligibility.Eligible)
                {
                    var seeker = world.Has<JobSeeker>(entity) ? world.Get<JobSeeker>(entity) : default;
                    world.Add(entity, new UnemploymentRecord(
                        tick,
                        seeker.DesiredSalary.Multiply(0.4m),
                        6,
                        true));
                }

                return new { genosId = eligibility.GenosId, eligible = eligibility.Eligible };
            }

            case TopUpPensionFundCommand topUp:
            {
                if (!topUp.Amount.IsPositive)
                    throw new InvalidOperationException("Top-up amount must be positive.");
                var paid = topUp.Amount.Min(economy.Government.Balance);
                if (!paid.IsPositive)
                    throw new InvalidOperationException("Government has insufficient funds.");
                economy.Government.Balance -= paid;
                economy.Pension.Balance += paid;
                economy.Ledger.Record(
                    Guid.NewGuid(),
                    tick,
                    LedgerKind.PensionTopUp,
                    EconomyAccountIds.Government,
                    EconomyAccountIds.PensionFund,
                    paid,
                    "pension.topup");
                economy.Emit(new PensionFundTopUp(
                    paid.Cents,
                    economy.Pension.Balance.Cents,
                    tick));
                return new { amount = paid.Cents, fundBalance = economy.Pension.Balance.Cents };
            }

            case ForceDeathCommand forceDeath:
            {
                if (!networkIds.TryGetEntity(new NetworkId(forceDeath.GenosId), out var entity) ||
                    !world.IsAlive(entity))
                    throw new InvalidOperationException("Genos not found.");
                if (world.Has<Dead>(entity))
                    return new { genosId = forceDeath.GenosId, alreadyDead = true };

                world.Add(entity, new Dead(tick, forceDeath.Cause));
                economy.Life.DeathQueue.Add(entity);
                economy.Life.DeathsThisYear++;
                return new { genosId = forceDeath.GenosId, cause = forceDeath.Cause.ToString() };
            }

            case AdvanceAgeCommand advanceAge:
            {
                if (!networkIds.TryGetEntity(new NetworkId(advanceAge.GenosId), out var entity) ||
                    !world.IsAlive(entity) || !world.Has<Alive>(entity))
                    throw new InvalidOperationException("Genos not found.");

                var years = Math.Max(1, advanceAge.Years);
                var alive = world.Get<Alive>(entity);
                alive.Age = Math.Min(economy.Life.Policy.MaxAge, alive.Age + years);
                world.Get<Alive>(entity) = alive;
                if (world.Has<Lifecycle>(entity))
                {
                    var lifecycle = world.Get<Lifecycle>(entity);
                    lifecycle.AgeTicks = Math.Min(
                        (long)economy.Life.Policy.MaxAge * clock.TicksPerYear,
                        lifecycle.AgeTicks + (long)years * clock.TicksPerYear);
                    lifecycle.LastAgedTick = tick;
                    world.Get<Lifecycle>(entity) = lifecycle;
                }
                else
                {
                    world.Add(entity, LifecycleFactory.Create(alive.Age, tick, clock, economy.Life.Policy));
                }

                new StageProgressionSystem(world, economy).Update(tick, clock);
                return new { genosId = advanceAge.GenosId, age = world.Get<Alive>(entity).Age };
            }

            case PauseImmigrationCommand pause:
            {
                economy.Life.ImmigrationState.Paused = pause.Paused;
                if (pause.Paused)
                    economy.Emit(new ImmigrationPaused("admin", tick));
                return new { paused = pause.Paused };
            }

            case TriggerImmigrationWaveCommand wave:
            {
                var count = Math.Max(1, wave.Count);
                economy.Life.ImmigrationState.ArrivalBudget += count;
                if (economy.Life.Immigration.TargetPopulation <= 0)
                    economy.Life.Immigration.TargetPopulation =
                        economy.Life.Index.TotalLiving + count;
                var before = economy.Life.ImmigrationState.ArrivalsThisYear;
                new PopulationInflowSystem(world, economy).Update(tick, clock);
                return new
                {
                    requested = count,
                    admitted = economy.Life.ImmigrationState.ArrivalsThisYear - before
                };
            }

            case SetEnrollmentCommand enrollment:
            {
                var repository = new SchoolRepository(world, networkIds, economy, mapContext);
                if (!repository.SetEnrollment(enrollment.GenosId, enrollment.SchoolId, enrollment.Enrolled))
                    throw new InvalidOperationException("Enrollment change failed.");
                return new
                {
                    genosId = enrollment.GenosId,
                    schoolId = enrollment.SchoolId,
                    enrolled = enrollment.Enrolled
                };
            }

            case CreateOfficeCommand create:
            {
                var repository = new OfficeRepository(world, networkIds, economy, mapContext);
                var id = repository.Add(
                    new NetworkId(create.CompanyId),
                    create.Name,
                    create.Capacity,
                    create.OperatingCost,
                    tick);
                return new { officeId = id.Value };
            }

            case UpdateOfficeCommand update:
            {
                var repository = new OfficeRepository(world, networkIds, economy, mapContext);
                if (!repository.Update(
                        new NetworkId(update.OfficeId),
                        update.Name,
                        update.Capacity,
                        update.OperatingCost,
                        tick))
                    throw new InvalidOperationException("Office not found.");
                return new { officeId = update.OfficeId };
            }

            case CloseOfficeCommand close:
            {
                var repository = new OfficeRepository(world, networkIds, economy, mapContext);
                if (!repository.Close(new NetworkId(close.OfficeId)))
                    throw new InvalidOperationException("Office not found.");
                return new { officeId = close.OfficeId };
            }

            case OpenJobPostingCommand open:
            {
                var repository = new JobPostingRepository(world, networkIds, economy);
                var id = repository.Open(
                    new NetworkId(open.CompanyId),
                    new NetworkId(open.OfficeId),
                    open.Position,
                    open.Salary,
                    open.Requirements,
                    open.Seats,
                    tick);
                return new { postingId = id.Value };
            }

            case CloseJobPostingCommand closePosting:
            {
                var repository = new JobPostingRepository(world, networkIds, economy);
                if (!repository.Close(new NetworkId(closePosting.PostingId), tick))
                    throw new InvalidOperationException("Job posting not found.");
                return new { postingId = closePosting.PostingId };
            }

            case UpdateJobPostingSalaryCommand salary:
            {
                var repository = new JobPostingRepository(world, networkIds, economy);
                if (!repository.UpdateSalary(new NetworkId(salary.PostingId), salary.Salary, tick))
                    throw new InvalidOperationException("Job posting not found.");
                return new { postingId = salary.PostingId, salary = salary.Salary.Cents };
            }

            case ResizeJobPostingCommand resize:
            {
                var repository = new JobPostingRepository(world, networkIds, economy);
                if (!repository.Resize(new NetworkId(resize.PostingId), resize.Seats, tick))
                    throw new InvalidOperationException("Job posting not found.");
                return new { postingId = resize.PostingId, seats = resize.Seats };
            }

            case InjectCapitalCommand capital:
            {
                var repository = new CompanyRepository(world, employmentIndex!, networkIds, economy, map: mapContext);
                if (!repository.InjectCapital(new NetworkId(capital.CompanyId), capital.Amount, tick))
                    throw new InvalidOperationException("Company not found.");
                return new { companyId = capital.CompanyId, amount = capital.Amount.Cents };
            }

            case FireEmployeeCommand fire:
            {
                var repository = new EmploymentRepository(world, employmentIndex!, networkIds, economy);
                if (!repository.Fire(fire.GenosNetworkId, tick, companyInitiated: true))
                    throw new InvalidOperationException("Employee not found.");
                return new { genosId = fire.GenosNetworkId };
            }

            case ResignEmployeeCommand resign:
            {
                var repository = new EmploymentRepository(world, employmentIndex!, networkIds, economy);
                if (!repository.Resign(resign.GenosNetworkId, tick))
                    throw new InvalidOperationException("Employee not found.");
                return new { genosId = resign.GenosNetworkId };
            }

            case IssueLoanCommand loanCommand:
            {
                var system = new CreditSystem(world, economy!);
                var loan = system.IssueLoan(
                    ResolveCompany(world, loanCommand.CompanyId),
                    loanCommand.Amount,
                    tick);
                if (loan is null)
                    throw new InvalidOperationException("Company is not eligible for a loan.");
                return new { loanId = loan.LoanId, amount = loan.Principal.Cents };
            }

            case RestructureCompanyCommand restructure:
            {
                var company = ResolveCompany(world, restructure.CompanyId);
                var account = economy!.Accounts.GetOrCreate(company, Money.Zero, tick);
                account.State = CompanySolvency.Insolvent;
                account.StateChangedAtTick = tick;
                economy.Accounts.Set(company, account);
                return new { companyId = restructure.CompanyId, state = account.State.ToString() };
            }

            case LiquidateCompanyCommand liquidate:
            {
                var company = ResolveCompany(world, liquidate.CompanyId);
                var account = economy!.Accounts.GetOrCreate(company, Money.Zero, tick);
                account.State = CompanySolvency.Insolvent;
                account.InsolventCycles = economy.Options.LiquidationGraceCycles;
                account.StateChangedAtTick = tick;
                economy.Accounts.Set(company, account);
                return new { companyId = liquidate.CompanyId, state = account.State.ToString() };
            }

            case CreatePropertyCommand createProperty:
            {
                var repository = new HousingRepository(world, networkIds, economy!);
                var id = repository.CreateProperty(
                    createProperty.OwnerId,
                    createProperty.Name,
                    createProperty.District,
                    createProperty.Units,
                    createProperty.Tier,
                    createProperty.MonthlyRent?.Units,
                    createProperty.Condition,
                    createProperty.Neighbourhood,
                    tick);
                return new { propertyId = id.Value };
            }

            case UpdatePropertyCommand updateProperty:
            {
                var repository = new HousingRepository(world, networkIds, economy!);
                if (!repository.UpdateProperty(
                        new NetworkId(updateProperty.PropertyId),
                        updateProperty.Name,
                        updateProperty.Condition,
                        updateProperty.MonthlyUpkeep,
                        tick))
                    throw new InvalidOperationException("Property not found.");
                return new { propertyId = updateProperty.PropertyId };
            }

            case UpdateHousingUnitCommand updateUnit:
            {
                var repository = new HousingRepository(world, networkIds, economy!);
                if (!repository.UpdateUnit(
                        new NetworkId(updateUnit.UnitId),
                        updateUnit.Tier,
                        updateUnit.Capacity,
                        updateUnit.BaseRent,
                        updateUnit.Condition))
                    throw new InvalidOperationException("Unit not found.");
                return new { unitId = updateUnit.UnitId };
            }

            case RepairPropertyCommand repair:
            {
                var repository = new HousingRepository(world, networkIds, economy!);
                if (!repository.Repair(new NetworkId(repair.PropertyId), repair.Amount, tick))
                    throw new InvalidOperationException("Property not found.");
                return new { propertyId = repair.PropertyId };
            }

            case AssignHousingCommand assign:
            {
                var repository = new HousingRepository(world, networkIds, economy!);
                if (!repository.Assign(assign.HouseholdId, assign.UnitId, tick))
                    throw new InvalidOperationException("Housing assignment failed.");
                return new { householdId = assign.HouseholdId, unitId = assign.UnitId };
            }

            case EvictHouseholdCommand evict:
            {
                var repository = new HousingRepository(world, networkIds, economy!);
                if (!repository.Evict(evict.HouseholdId, evict.Immediate, tick))
                    throw new InvalidOperationException("Eviction failed.");
                return new { householdId = evict.HouseholdId, immediate = evict.Immediate };
            }

            case StartConstructionCommand construction:
            {
                var repository = new HousingRepository(world, networkIds, economy!);
                var project = repository.StartConstruction(
                    construction.DeveloperId,
                    construction.District,
                    construction.Tier,
                    construction.Units,
                    tick);
                return new { projectId = NetworkIdOf(world, project) };
            }

            case CancelConstructionCommand cancel:
            {
                var repository = new HousingRepository(world, networkIds, economy!);
                if (!repository.CancelConstruction(cancel.ProjectId, tick))
                    throw new InvalidOperationException("Construction project not found.");
                return new { projectId = cancel.ProjectId };
            }

            case SetRentIndexCommand rentIndex:
            {
                new HousingRepository(world, networkIds, economy!).SetMarketIndex(rentIndex.Index);
                return new { index = economy!.Housing.Market.Index };
            }

            case SpawnPopulationCommand spawn:
            {
                var plan = new PopulationPlan
                {
                    Adults = spawn.Adults,
                    Children = spawn.Children,
                    ExpectedMonthlyIncome = spawn.ExpectedMonthlyIncome,
                    ShelterBeds = spawn.ShelterBeds,
                    BasicUnits = spawn.BasicUnits,
                    ComfortableUnits = spawn.ComfortableUnits,
                    LuxuryUnits = spawn.LuxuryUnits
                };
                var assigner = new HouseholdAssigner(world, networkIds, economy!);
                return assigner.Spawn(plan, spawn.Seed, tick);
            }

            case CreateHouseholdCommand createHousehold:
            {
                var repository = new HouseholdRepository(world, networkIds, economy!);
                var id = repository.Create(createHousehold.HeadGenosId, tick);
                return new { householdId = id.Value };
            }

            case AddHouseholdMemberCommand addMember:
            {
                var repository = new HouseholdRepository(world, networkIds, economy!);
                if (!repository.AddMember(
                        new NetworkId(addMember.HouseholdId),
                        addMember.GenosId,
                        addMember.Role,
                        tick))
                    throw new InvalidOperationException("Household not found.");
                return new { householdId = addMember.HouseholdId, genosId = addMember.GenosId };
            }

            case RemoveHouseholdMemberCommand removeMember:
            {
                var repository = new HouseholdRepository(world, networkIds, economy!);
                if (!repository.RemoveMember(
                        new NetworkId(removeMember.HouseholdId),
                        removeMember.GenosId,
                        tick))
                    throw new InvalidOperationException("Household membership not found.");
                return new { householdId = removeMember.HouseholdId, genosId = removeMember.GenosId };
            }

            case PurchaseHomeCommand purchase:
            {
                var repository = new HousingRepository(world, networkIds, economy!);
                if (!repository.Purchase(purchase.HouseholdId, purchase.UnitId, tick))
                    throw new InvalidOperationException("Purchase failed.");
                return new { householdId = purchase.HouseholdId, unitId = purchase.UnitId };
            }

            case SellHomeCommand sell:
            {
                var repository = new HousingRepository(world, networkIds, economy!);
                if (!repository.Sell(sell.HouseholdId, sell.UnitId, sell.BuyerHouseholdId, tick))
                    throw new InvalidOperationException("Sale failed.");
                return new { householdId = sell.HouseholdId, unitId = sell.UnitId, buyer = sell.BuyerHouseholdId };
            }

            case ForcePartnershipCommand forcePartnership:
            {
                var first = ResolveGenos(world, forcePartnership.GenosAId);
                var second = ResolveGenos(world, forcePartnership.GenosBId);
                if (!forcePartnership.OverrideEligibility)
                {
                    var eligibility = EligibilityPolicy.Evaluate(
                        world, relationshipIndex, first, second, relationshipOptions);
                    if (!eligibility.Eligible)
                        throw new InvalidOperationException(
                            $"Pair is not eligible: {eligibility.Code} — {eligibility.Reason}");
                }

                if (!relationshipService!.TryCreatePair(
                        first, second, RelationshipKind.Partner,
                        RelationshipSource.Admin, tick, out _, out _, out var error))
                    throw new InvalidOperationException($"Cannot create partnership: {error}.");

                economy!.Emit(new PartnershipFormed(
                    forcePartnership.GenosAId, forcePartnership.GenosBId, 0, tick));
                EmitFamilyAdminAction(
                    forcePartnership, "force-partnership", forcePartnership.GenosAId, forcePartnership.GenosBId, 0);
                return new
                {
                    genosAId = forcePartnership.GenosAId,
                    genosBId = forcePartnership.GenosBId,
                    overrideEligibility = forcePartnership.OverrideEligibility
                };
            }

            case EndPartnershipCommand endPartnership:
            {
                var first = ResolveGenos(world, endPartnership.GenosAId);
                var second = ResolveGenos(world, endPartnership.GenosBId);
                if (!relationshipService!.EndPartnership(first, second, tick))
                    throw new InvalidOperationException("No active partnership exists for the pair.");

                economy!.Emit(new PartnershipEnded(
                    endPartnership.GenosAId, endPartnership.GenosBId, endPartnership.Reason, tick));
                EmitFamilyAdminAction(
                    endPartnership, "end-partnership", endPartnership.GenosAId, endPartnership.GenosBId, 0);
                return new { genosAId = endPartnership.GenosAId, genosBId = endPartnership.GenosBId };
            }

            case StartPregnancyCommand startPregnancy:
            {
                var carrying = ResolveGenos(world, startPregnancy.CarryingParentId);
                var other = ResolveGenos(world, startPregnancy.OtherParentId);
                var dueTick = tick + (long)reproductionOptions.PregnancyMonths * clock.TicksPerMonth;
                var health = world.Has<Health>(carrying)
                    ? (int)world.Get<Health>(carrying).Value
                    : 100;
                if (!pregnancyService!.TryStart(
                        carrying, other, tick, dueTick, health,
                        PregnancySource.Admin, reproductionOptions, out var pregnancy, out var error))
                    throw new InvalidOperationException($"Cannot start pregnancy: {error}.");

                var pregnancyId = GetNetworkId(world, pregnancy);
                economy!.Emit(new PregnancyStarted(
                    pregnancyId, startPregnancy.CarryingParentId, startPregnancy.OtherParentId,
                    tick, dueTick, tick));
                EmitFamilyAdminAction(
                    startPregnancy, "start-pregnancy", startPregnancy.CarryingParentId,
                    startPregnancy.OtherParentId, pregnancyId);
                return new { pregnancyId, dueTick };
            }

            case CancelPregnancyCommand cancelPregnancy:
            {
                if (!networkIds.TryGetEntity(new NetworkId(cancelPregnancy.PregnancyId), out var pregnancy) ||
                    !world.IsAlive(pregnancy) || !world.Has<Pregnancy>(pregnancy))
                    throw new InvalidOperationException("Pregnancy not found.");
                if (!pregnancyService!.Cancel(pregnancy, tick))
                    throw new InvalidOperationException("Pregnancy is already resolved.");

                economy!.Emit(new PregnancyCancelled(
                    cancelPregnancy.PregnancyId, cancelPregnancy.Reason, tick));
                EmitFamilyAdminAction(
                    cancelPregnancy, "cancel-pregnancy", cancelPregnancy.PregnancyId, 0, 0);
                return new { pregnancyId = cancelPregnancy.PregnancyId };
            }

            case AssignGuardianCommand assignGuardian:
            {
                var child = ResolveGenos(world, assignGuardian.ChildId);
                var guardian = ResolveGenos(world, assignGuardian.GuardianId);
                if (!guardianshipService!.AssignGuardian(
                        child, guardian, tick, assignGuardian.Reason, out var guardianError))
                    throw new InvalidOperationException($"Cannot assign guardian: {guardianError}.");

                EmitFamilyAdminAction(
                    assignGuardian, "assign-guardian", assignGuardian.ChildId, assignGuardian.GuardianId, 0);
                return new { childId = assignGuardian.ChildId, guardianId = assignGuardian.GuardianId };
            }

            case ReleaseTrustCommand releaseTrust:
            {
                if (!networkIds.TryGetEntity(new NetworkId(releaseTrust.TrustId), out var trust) ||
                    !world.IsAlive(trust) || !world.Has<TrustAccount>(trust))
                    throw new InvalidOperationException("Trust not found.");
                if (!trustService!.ReleaseNow(trust, releaseTrust.Reason, tick))
                    throw new InvalidOperationException("Trust could not be released.");

                EmitFamilyAdminAction(
                    releaseTrust, "release-trust", releaseTrust.TrustId, 0, 0);
                return new { trustId = releaseTrust.TrustId };
            }

            case SetPlayerContinuationCommand setContinuation:
            {
                if (!playerRegistry.TryGet(setContinuation.PlayerId, out var profile))
                    throw new InvalidOperationException("Player not found.");
                if (!Enum.TryParse<PlayerContinuationPolicy>(setContinuation.Policy, ignoreCase: true, out var policy))
                    throw new InvalidOperationException("Unknown continuation policy.");

                profile.ContinuationPolicy = policy;
                profile.Observer = policy == PlayerContinuationPolicy.Observer;
                economy!.Emit(new PlayerAdminActionApplied(
                    setContinuation.CommandId,
                    "set-continuation",
                    setContinuation.IssuedBy,
                    setContinuation.PlayerId,
                    setContinuation.Reason,
                    tick,
                    policy.ToString()));
                return new { playerId = profile.PlayerId, policy = policy.ToString() };
            }

            case DetachPlayerGenosCommand detach:
            {
                if (!playerRegistry.TryGet(detach.PlayerId, out var profile))
                    throw new InvalidOperationException("Player not found.");

                var previousGenosId = profile.ControlledGenos != Entity.Null &&
                                    world.IsAlive(profile.ControlledGenos)
                    ? GetNetworkId(world, profile.ControlledGenos)
                    : profile.LastGenosNetworkId;
                if (profile.ControlledGenos != Entity.Null && world.IsAlive(profile.ControlledGenos) &&
                    world.Has<PlayerControlled>(profile.ControlledGenos))
                {
                    world.Remove<PlayerControlled>(profile.ControlledGenos);
                }
                profile.LastGenosNetworkId = previousGenosId;
                profile.ControlledGenos = Entity.Null;
                profile.AwaitingContinuation = true;
                economy!.Emit(new PlayerAwaitingContinuation(
                    previousGenosId,
                    profile.PlayerId,
                    tick));
                economy.Emit(new PlayerAdminActionApplied(
                    detach.CommandId,
                    "detach",
                    detach.IssuedBy,
                    detach.PlayerId,
                    detach.Reason,
                    tick));
                return new { playerId = profile.PlayerId, detached = true };
            }

            case ForcePlayerContinuationCommand forceContinuation:
            {
                if (!playerRegistry.TryGet(forceContinuation.PlayerId, out var profile))
                    throw new InvalidOperationException("Player not found.");
                if (!Enum.TryParse<PlayerContinuationPolicy>(forceContinuation.Policy, ignoreCase: true, out var policy))
                    throw new InvalidOperationException("Unknown continuation policy.");

                profile.ContinuationPolicy = policy;
                profile.Observer = policy == PlayerContinuationPolicy.Observer;
                if (profile.ControlledGenos != Entity.Null && world.IsAlive(profile.ControlledGenos) &&
                    world.Has<PlayerControlled>(profile.ControlledGenos))
                {
                    world.Remove<PlayerControlled>(profile.ControlledGenos);
                }
                profile.LastGenosNetworkId = profile.ControlledGenos != Entity.Null &&
                                           world.IsAlive(profile.ControlledGenos)
                    ? GetNetworkId(world, profile.ControlledGenos)
                    : profile.LastGenosNetworkId;
                profile.ControlledGenos = Entity.Null;
                profile.AwaitingContinuation = true;
                economy!.Emit(new PlayerAdminActionApplied(
                    forceContinuation.CommandId,
                    "force-continuation",
                    forceContinuation.IssuedBy,
                    forceContinuation.PlayerId,
                    forceContinuation.Reason,
                    tick,
                    policy.ToString()));
                return new { playerId = profile.PlayerId, policy = policy.ToString(), awaiting = true };
            }

            case RestockStoreCommand restock:
            {
                if (!networkIds.TryGetEntity(new NetworkId(restock.StoreNetworkId), out var store) ||
                    !world.Has<Office>(store))
                    throw new InvalidOperationException("Store not found.");

                var grocery = new Genelife.Consumption.GroceryStoreService(
                    world,
                    economy!,
                    entity => networkIds.AllocateInfrastructure(entity));
                var outcome = grocery.RestockStore(store, tick, economy!.Clock.MonthOfYear(tick));
                economy.Emit(new ConsumptionAdminActionApplied(
                    restock.CommandId,
                    "restock",
                    restock.IssuedBy,
                    restock.StoreNetworkId.ToString(),
                    restock.Reason,
                    tick));
                if (outcome.Needed && !outcome.Restocked)
                    throw new InvalidOperationException(
                        "Restock failed: neither the store nor the government can fund the supplier cost.");
                return new
                {
                    store = restock.StoreNetworkId,
                    restocked = outcome.Restocked,
                    units = outcome.Units,
                    costCents = outcome.Cost.Cents
                };
            }

            case RepairUtilityNetworkCommand repair:
            {
                if (!Enum.TryParse<UtilityService>(repair.Service, ignoreCase: true, out var service))
                    throw new InvalidOperationException("Unknown utility service.");

                var utility = new Genelife.Consumption.UtilityNetworkService(
                    world,
                    economy!,
                    entity => networkIds.AllocateInfrastructure(entity),
                    economy!.UtilityOptions);
                var cost = Money.FromUnits(repair.Units * 2m);
                if (!utility.ExpandCapacity(service, repair.Units, cost, tick))
                    throw new InvalidOperationException("Utility network repair failed.");

                economy.Emit(new ConsumptionAdminActionApplied(
                    repair.CommandId,
                    "utility-repair",
                    repair.IssuedBy,
                    repair.Service,
                    repair.Reason,
                    tick));
                return new { service = service.ToString(), units = repair.Units };
            }

            default:
                throw new InvalidOperationException("Unknown admin command.");
        }
    }

    public Entity ResolveGenos(World world, ulong networkId)
    {
        if (!networkIds.TryGetEntity(new NetworkId(networkId), out var entity) ||
            !world.IsAlive(entity) || !world.Has<Alive>(entity) || world.Has<Dead>(entity))
            throw new InvalidOperationException($"Genos {networkId} not found.");
        return entity;
    }

    public void EmitFamilyAdminAction(
        AdminCommand command,
        string action,
        ulong subjectA,
        ulong subjectB,
        ulong subjectC)
    {
        var reason = command switch
        {
            ForcePartnershipCommand force => force.Reason,
            EndPartnershipCommand end => end.Reason,
            StartPregnancyCommand start => start.Reason,
            CancelPregnancyCommand cancel => cancel.Reason,
            AssignGuardianCommand assign => assign.Reason,
            ReleaseTrustCommand release => release.Reason,
            _ => string.Empty
        };

        economy?.Emit(new FamilyAdminActionApplied(
            command.CommandId,
            action,
            command.IssuedBy,
            reason,
            subjectA,
            subjectB,
            subjectC,
            tick));
    }

    public Entity ResolveCompany(World world, ulong networkId)
    {
        if (!networkIds.TryGetEntity(new NetworkId(networkId), out var entity) ||
            !world.IsAlive(entity) ||
            !world.Has<CompanyName>(entity))
            throw new InvalidOperationException("Company not found.");
        return entity;
    }

    public void DestroyByNetworkId(World world, ulong networkId)
    {
        var query = new QueryDescription().WithAll<NetworkId>();
        world.Query(in query, (Entity entity, ref NetworkId nid) =>
        {
            if (nid.Value == networkId)
                world.Destroy(entity);
        });
    }

    public void SetEntityAction(World world, ulong networkId, string actionType)
    {
        if (!Enum.TryParse<ActionType>(actionType, ignoreCase: true, out var action))
            return;

        var query = new QueryDescription().WithAll<NetworkId>();
        world.Query(in query, (Entity entity, ref NetworkId nid) =>
        {
            if (nid.Value == networkId && world.Has<CurrentAction>(entity))
            {
                ref var ca = ref world.Get<CurrentAction>(entity);
                ca = new CurrentAction(action, 0f);
            }
        });
    }
}
