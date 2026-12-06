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
/// Rebuilds a whole world from a persisted snapshot: entities, then the registries, indices and
/// economy state that hang off them.
///
/// <para>
/// Assumes the caller holds the engine's write lock. <c>Restore</c> is called from
/// <c>SimulationEngine.RestoreCore</c> immediately after <c>Initialize</c> has built the world from
/// the saved map spec, and it never takes the lock itself (it cannot: <c>@lock</c> is private to the
/// engine).
/// </para>
/// </summary>
internal sealed class WorldRestore
{
    private readonly SimulationEngine engine;

    public WorldRestore(SimulationEngine engine) => this.engine = engine;

    // The engine owns the world, its services and the lock; these forwards are plain reads of the
    // state the restore rebuilds into. `tick` is the one field the restore writes back.
    private World? world => engine.WorldUnlocked;
    private EconomyContext? economy => engine.EconomyUnlocked;
    private MapContext? mapContext => engine.MapContextUnlocked;
    private long tick { get => engine.TickUnlocked; set => engine.SetTick(value); }
    private NetworkIdRegistry networkIdsState => engine.NetworkIdsUnlocked;
    private SimulationClock clock => engine.ClockState;
    private RelationshipIndex relationshipIndex => engine.RelationshipIndexUnlocked;
    private RelationshipCache relationshipCache => engine.RelationshipCacheUnlocked;
    private PregnancyIndex pregnancyIndex => engine.PregnancyIndexUnlocked;
    private EmploymentIndex? employmentIndex => engine.EmploymentIndexUnlocked;
    private RelationshipService? relationshipService => engine.RelationshipServiceUnlocked;
    private GuardianshipService? guardianshipService => engine.GuardianshipServiceUnlocked;
    private PregnancyService? pregnancyService => engine.PregnancyServiceUnlocked;
    private TrustService? trustService => engine.TrustServiceUnlocked;
    private InheritanceOptions inheritanceOptions => engine.InheritanceOptionsUnlocked;
    private PlayerRegistry playerRegistry => engine.PlayerRegistryUnlocked;
    private Genelife.Social.SocialGraphService socialGraph => engine.SocialGraphUnlocked;
    private Genelife.Social.SocialPrivacyRegistry? socialPrivacy => engine.SocialPrivacyUnlocked;
    private Genelife.Family.PlayerRelationshipService? playerRelationships => engine.PlayerRelationshipsUnlocked;
    private RelationshipOptions relationshipOptions => engine.RelationshipOptionsUnlocked;
    private ReproductionOptions reproductionOptions => engine.ReproductionOptionsUnlocked;
    private FamilyHousingPolicy familyHousingPolicy => engine.FamilyHousingPolicyUnlocked;
    private GuardianshipOptions guardianshipOptions => engine.GuardianshipOptionsUnlocked;
    private SystemRegistry? systems => engine.SystemsUnlocked;
    private Metrics metrics => engine.MetricsUnlocked;
    private static readonly QueryDescription PlayerOwnedQuery =
        new QueryDescription().WithAll<PlayerControlled>();
    private int RandomSeed { get => engine.RandomSeed; set => engine.RandomSeed = value; }
    private MovementOptions MovementOptions => engine.MovementOptions;
    private static ulong GetNetworkId(World world, Entity entity) => SimulationEngine.GetNetworkId(world, entity);
    private void EmitMapGenerated(long eventTick) => engine.EmitMapGeneratedUnlocked(eventTick);
    private void EmitAllMapBuildings(long eventTick) => engine.EmitAllMapBuildingsUnlocked(eventTick);
    private void RebuildMovementRequests() => engine.RebuildMovementRequestsUnlocked();

    /// <summary>
    /// Applies one persisted state on top of the freshly initialised world. The caller holds the
    /// world write lock; this method assumes it and never takes it.
    /// </summary>
    public void Restore(PersistedWorldState state, NetworkIdRegistry networkIds, PersistedMapRestorePlan? plan)
    {
        // Schema v17+ persists the world as its spec; the map is rebuilt on restore. From v19 on,
        // the save also carries the store's edits, which are rehydrated on top of that rebuilt base.
        if (plan is not null)
        {
            // The plane Initialize just built from the saved spec (validated above: the generator
            // identity, the field-by-field options and the signature's own digests), so the tiles
            // are the ones a creation of this world makes — no second run, no second generator.
            var generated = mapContext!.Generated;

            if (plan.HasEdits)
            {
                var store = generated.ChunkStore
                    ?? throw new InvalidOperationException(
                        "The persisted world carries edits, but the regenerated map has no chunk store to apply them to.");

                // Baked records + journal deltas + revisions, with no materialisation. The grid may
                // have cached base chunks while spawning; those predate the edits and must go.
                store.Rehydrate(plan.Store);
                generated.Tiles.InvalidateAll();
            }

            mapContext.LoadRestored(generated, plan.LayoutVersion);
        }

        var genosEntities = new Dictionary<ulong, Entity>();
        var companyEntities = new Dictionary<ulong, Entity>();
        var officeEntities = new Dictionary<ulong, Entity>();
        var postingEntities = new Dictionary<ulong, Entity>();

        foreach (var company in state.Companies)
        {
            var entity = world!.Create(new CompanyName(company.Name));
            var networkId = new NetworkId(company.NetworkId);
            world.Add(entity, networkId);
            networkIds.AllocateWithValue(entity, networkId);
            companyEntities[company.NetworkId] = entity;

            var account = CompanyAccount.Create(new Money(company.BalanceCents), company.StateChangedTick);
            account.ReservedForPayroll = new Money(company.ReservedCents);
            account.RevenueLastCycle = new Money(company.RevenueLastCycleCents);
            account.WagesLastCycle = new Money(company.WagesLastCycleCents);
            account.CostsLastCycle = new Money(company.CostsLastCycleCents);
            account.InterestPaidLastCycle = new Money(company.InterestPaidLastCycleCents);
            account.RevenueThisCycle = new Money(company.RevenueThisCycleCents);
            account.WagesThisCycle = new Money(company.WagesThisCycleCents);
            account.CostsThisCycle = new Money(company.CostsThisCycleCents);
            account.InterestPaidThisCycle = new Money(company.InterestPaidThisCycleCents);
            account.Arrears = new Money(company.ArrearsCents);
            account.TaxArrears = new Money(company.TaxArrearsCents);
            account.LossCarryForward = new Money(company.LossCarryForwardCents);
            account.LossCarryForwardExpiresAtTick = company.LossCarryForwardExpiresAtTick;
            account.ArrearsCycles = company.ArrearsCycles;
            account.InsolventCycles = company.InsolventCycles;
            account.HiringFrozen = company.HiringFrozen;
            if (Enum.TryParse<CompanySolvency>(company.Solvency, out var solvency))
                account.State = solvency;
            world.Add(entity, account);
        }

        foreach (var office in state.Offices)
        {
            if (!companyEntities.TryGetValue(office.CompanyNetworkId, out var company))
                continue;
            var entity = world!.Create(new Office(
                office.Name,
                company,
                office.Capacity,
                new Money(office.OperatingCostCents),
                office.SeatsUsed,
                office.IsClosed));
            var networkId = new NetworkId(office.NetworkId);
            world.Add(entity, networkId);
            networkIds.AllocateWithValue(entity, networkId);
            officeEntities[office.NetworkId] = entity;
        }

        foreach (var posting in state.Postings)
        {
            if (!companyEntities.TryGetValue(posting.CompanyNetworkId, out var company))
                continue;
            if (!officeEntities.TryGetValue(posting.OfficeNetworkId, out var office))
                continue;

            var entity = world!.Create(new JobPosting(
                company,
                office,
                posting.Position,
                new Money(posting.SalaryCents),
                (Skill)posting.Requirements,
                posting.OpenSeats,
                posting.TotalSeats,
                posting.PostedAtTick,
                posting.IsClosed));
            var networkId = new NetworkId(posting.NetworkId);
            world.Add(entity, networkId);
            networkIds.AllocateWithValue(entity, networkId);
            postingEntities[posting.NetworkId] = entity;

            for (var i = 0; i < posting.OpenSeats; i++)
                world.Create(new OpenPosition(entity));
        }

        var schoolEntities = new Dictionary<ulong, Entity>();
        foreach (var school in state.Schools)
        {
            Entity owner = Entity.Null;
            if (school.OwnerNetworkId != 0)
                companyEntities.TryGetValue(school.OwnerNetworkId, out owner);

            var component = new Genelife.Components.Life.School(
                school.Name,
                school.District,
                school.Capacity,
                school.Quality,
                (Skill)school.Emphasis,
                new Money(school.MonthlyCostCents),
                owner)
            {
                Enrolled = school.Enrolled
            };
            var entity = world!.Create(component);
            var networkId = new NetworkId(school.NetworkId);
            world.Add(entity, networkId);
            networkIds.AllocateWithValue(entity, networkId);
            schoolEntities[school.NetworkId] = entity;
        }

        var restoredTick = state.Tick;
        foreach (var genos in state.Genoses)
        {
            var stage = Enum.TryParse<LifeStage>(genos.Stage, out var savedStage)
                ? savedStage
                : LifecycleClassifier.Classify(genos.Age, economy.Life.Policy);
            var ageTicks = genos.AgeTicks > 0
                ? genos.AgeTicks
                : LifecycleFactory.Create(genos.Age, restoredTick, clock, economy.Life.Policy, genos.NetworkId.GetHashCode()).AgeTicks;
            var cause = Enum.TryParse<StageTransitionCause>(genos.StageCause, out var savedCause)
                ? savedCause
                : StageTransitionCause.Restored;
            var lastAgedTick = !state.LifecycleMigrated && genos.LastAgedTick == 0
                ? restoredTick
                : genos.LastAgedTick;

            var profile = new SkillProfile
            {
                Programming = genos.SkillProgramming,
                Art = genos.SkillArt,
                Cooking = genos.SkillCooking,
                Medical = genos.SkillMedical,
                Engineering = genos.SkillEngineering,
                Sales = genos.SkillSales
            };

            Traits traits;
            if (!genos.TraitsMigrated)
            {
                traits = TraitsGenerator.Create(
                    RandomSeed, genos.NetworkId, TraitSource.Migration, economy.Genetics);
                TraitValidation.EnsureValid(traits, genos.NetworkId);
                // Persist the generated values on the in-memory state so a second
                // restore of the same object cannot backfill a different trait set.
                genos.EyeColor = (int)traits.EyeColor;
                genos.HairColor = (int)traits.HairColor;
                genos.Handedness = (int)traits.Handedness;
                genos.Morphotype = (int)traits.Morphotype;
                genos.Aptitude = (int)traits.Aptitude;
                genos.HeightPotential = (int)traits.HeightPotential;
                genos.Sex = (int)traits.Sex;
                genos.Temperament = (int)traits.Temperament;
                genos.SkinTone = (int)traits.SkinTone;
                genos.FaceShape = (int)traits.FaceShape;
                genos.AppearanceVersion = AppearanceDescriptor.CurrentVersion;
                genos.AppearanceMigrated = true;
                genos.TraitsMigrated = true;
            }
            else
            {
                if (!genos.AppearanceMigrated)
                {
                    var (skin, face) = AppearanceDerivation.BackfillGenes(
                        RandomSeed, genos.NetworkId, AppearanceDescriptor.CurrentVersion);
                    genos.SkinTone = (int)skin;
                    genos.FaceShape = (int)face;
                    genos.AppearanceVersion = AppearanceDescriptor.CurrentVersion;
                    genos.AppearanceMigrated = true;
                    economy?.Emit(new AppearanceMigrated(
                        genos.NetworkId,
                        AppearanceDescriptor.CurrentVersion,
                        genos.SkinTone,
                        genos.FaceShape,
                        0));
                }

                if (genos.AppearanceVersion > AppearanceDescriptor.CurrentVersion)
                {
                    throw new InvalidOperationException(
                        $"Genos {genos.NetworkId} has appearance version {genos.AppearanceVersion}, " +
                        $"newer than supported version {AppearanceDescriptor.CurrentVersion}.");
                }

                traits = new Traits
                {
                    EyeColor = (EyeColor)genos.EyeColor,
                    HairColor = (HairColor)genos.HairColor,
                    Handedness = (Handedness)genos.Handedness,
                    Morphotype = (Morphotype)genos.Morphotype,
                    Aptitude = (Aptitude)genos.Aptitude,
                    HeightPotential = (HeightPotential)genos.HeightPotential,
                    Sex = (Sex)genos.Sex,
                    Temperament = (Temperament)genos.Temperament,
                    SkinTone = (SkinTone)genos.SkinTone,
                    FaceShape = (FaceShape)genos.FaceShape
                };
                TraitValidation.EnsureValid(traits, genos.NetworkId);

                var descriptor = AppearanceDerivation.Derive(
                    traits,
                    genos.Age,
                    genos.NetworkId,
                    (byte)genos.AppearanceVersion);
                AppearanceValidation.EnsureValid(descriptor, $"network id {genos.NetworkId}");
            }

            var spawnTile = ResolveRestoredTile(genos);
            var (spawnX, spawnY) = mapContext is not null
                ? mapContext.Options.ToWorld(spawnTile)
                : (genos.X, genos.Y);

            var entity = world!.Create(
                new GenName(genos.Name),
                new Needs { Hunger = genos.Hunger, Energy = genos.Energy, Hygiene = genos.Hygiene, Bladder = genos.Bladder },
                new CurrentAction(
                    Enum.TryParse<ActionType>(genos.ActionType, out var at) ? at : ActionType.Idle,
                    genos.TimeRemaining),
                new Alive(genos.Age),
                new Location(spawnX, spawnY),
                profile,
                new Health(genos.HealthValue <= 0f ? HealthSystem.InitialForAge(genos.Age) : genos.HealthValue)
                {
                    DeclineRate = genos.HealthDeclineRate,
                    LastCareTick = genos.HealthLastCareTick,
                    ChronicConditions = genos.ChronicConditions
                },
                new Lifecycle(stage, ageTicks, genos.StageEnteredTick, cause, lastAgedTick)
                {
                    MaxAgeFlagged = genos.MaxAgeFlagged
                },
                traits
            );

            var walletCents = genos.WalletBalanceCents != 0
                ? genos.WalletBalanceCents
                : (long)Math.Round((decimal)genos.WalletBalance * 100m);
            if (genos.HasWallet || walletCents != 0 || genos.EmployerNetworkId != 0)
                world.Add(entity, new Wallet(new Money(walletCents)));

            if (genos.SavingsBalanceCents != 0)
                world.Add(entity, new SavingsAccount(new Money(genos.SavingsBalanceCents)));

            if (genos.UnmetDemandCents != 0 || genos.LastSpendCents != 0 || genos.ConsumptionLifetimeCents != 0)
            {
                world.Add(entity, new ConsumptionState
                {
                    UnmetDemand = new Money(genos.UnmetDemandCents),
                    LastCycleSpent = new Money(genos.LastSpendCents),
                    LifetimeSpent = new Money(genos.ConsumptionLifetimeCents),
                    LastSpendTick = state.Tick
                });
            }

            if (genos.PensionEmployeeCents != 0 || genos.PensionEmployerCents != 0)
            {
                world.Add(entity, new PensionAccount
                {
                    EmployeeContributions = new Money(genos.PensionEmployeeCents),
                    EmployerContributions = new Money(genos.PensionEmployerCents),
                    ContributingCycles = genos.PensionCycles
                });
            }

            var networkId = new NetworkId(genos.NetworkId);
            world.Add(entity, networkId);
            networkIds.AllocateWithValue(entity, networkId);
            genosEntities[genos.NetworkId] = entity;

            if (genos.BirthPregnancyNetworkId != 0)
            {
                world.Add(entity, new BirthRecord
                {
                    PregnancyNetworkId = genos.BirthPregnancyNetworkId,
                    BornTick = genos.BirthTick
                });
            }

            if (mapContext is not null)
            {
                world.Add(entity, new TilePosition(spawnTile));
                if (genos.HasMoveTarget)
                    world.Add(entity, new MoveTarget(new TileCoord(genos.MoveTargetX, genos.MoveTargetY)));

                var movement = new MovementState(MovementOptions.PlayerSpeedTilesPerSecond);
                if (genos.MoveProgress > 0f || genos.MoveToX != 0 || genos.MoveToY != 0)
                {
                    movement.From = new TileCoord(genos.MoveFromX, genos.MoveFromY);
                    movement.To = new TileCoord(genos.MoveToX, genos.MoveToY);
                    movement.Progress = genos.MoveProgress;
                    movement.IsMoving = genos.MoveProgress > 0f;
                }
                world.Add(entity, movement);
            }

            if (genos.IsLookingForWork)
                world.Add(entity, new JobSeeker(
                    true,
                    profile.ToMask(),
                    genos.DesiredSalaryCents > 0 ? new Money(genos.DesiredSalaryCents) : Money.FromUnits(1000m)));

            if (genos.PlayerId != null)
                world.Add(entity, new PlayerControlled(genos.PlayerId));

            if (genos.EnrollmentSchoolNetworkId != 0 || genos.IsUnenrolled)
            {
                var schoolEntity = genos.EnrollmentSchoolNetworkId != 0 &&
                                   schoolEntities.TryGetValue(genos.EnrollmentSchoolNetworkId, out var school)
                    ? school
                    : Entity.Null;
                world.Add(entity, new Enrollment(
                    schoolEntity,
                    genos.StageEnteredTick,
                    genos.EnrollmentAttendance <= 0f ? 0.5f : genos.EnrollmentAttendance,
                    genos.IsUnenrolled || schoolEntity == Entity.Null)
                {
                    MonthsAttended = genos.EnrollmentMonths
                });
            }

            if (genos.IsDead)
            {
                world.Add(entity, new Dead(
                    genos.DeathTick == 0 ? restoredTick : genos.DeathTick,
                    Enum.TryParse<DeathCause>(genos.DeathCause, out var deathCause) ? deathCause : DeathCause.Other));
            }
        }

        foreach (var genos in state.Genoses)
        {
            if (!genosEntities.TryGetValue(genos.NetworkId, out var entity))
                continue;
            if (genos.EmployerNetworkId == 0 || genos.SalaryCents <= 0)
                continue;
            if (!companyEntities.TryGetValue(genos.EmployerNetworkId, out var company))
                continue;
            officeEntities.TryGetValue(genos.OfficeNetworkId, out var office);

            var employee = new Employee(
                company,
                office,
                genos.Position,
                new Money(genos.SalaryCents))
            {
                Seniority = Enum.TryParse<Seniority>(genos.Seniority, out var seniority)
                    ? seniority
                    : Seniority.Associate,
                HiredAtTick = genos.HiredAtTick
            };
            world!.Add(entity, employee);
            if (genos.WagePaidDay > 0)
                world.Add(entity, new WageDay { LastPaidDay = genos.WagePaidDay });
            world.Add(entity, new EmploymentRecord(genos.HiredAtTick)
            {
                Attendance = genos.EmploymentAttendance,
                Performance = genos.EmploymentPerformance,
                TenureCycles = genos.EmploymentTenureCycles,
                Warnings = genos.EmploymentWarnings,
                ShiftsCompleted = genos.EmploymentShiftsCompleted,
                ShiftsExpected = genos.EmploymentShiftsExpected,
                Interruptions = genos.EmploymentInterruptions,
                ConsecutiveLowMonths = genos.EmploymentConsecutiveLowMonths,
                HighPerformanceMonths = genos.EmploymentHighPerformanceMonths,
                LastReviewTick = genos.EmploymentLastReviewTick
            });
            if (genos.WorkOfficeNetworkId != 0 &&
                officeEntities.TryGetValue(genos.WorkOfficeNetworkId, out var workOffice))
            {
                world.Add(entity, new WorkSchedule(workOffice)
                {
                    IsAtWork = genos.IsAtWork,
                    ShiftTicksRemaining = genos.ShiftTicksRemaining,
                    LastShiftStartTick = genos.LastShiftStartTick,
                    LastShiftEndTick = genos.LastShiftEndTick,
                    ShiftsCompleted = genos.WorkShiftsCompleted,
                    ShiftsInterrupted = genos.WorkShiftsInterrupted
                });
            }
            else
            {
                world.Add(entity, new WorkSchedule(office));
            }
            employmentIndex!.Add(company, entity);
        }

        foreach (var genos in state.Genoses)
        {
            if (!genosEntities.TryGetValue(genos.NetworkId, out var entity))
                continue;
            if (genos.ClaimCompanyNetworkId == 0)
                continue;
            if (!companyEntities.TryGetValue(genos.ClaimCompanyNetworkId, out var claimCompany))
                continue;
            if (genos.UnpaidNetCents == 0 && genos.UnpaidGrossCents == 0 && genos.SeveranceCents == 0)
                continue;

            world!.Add(entity, new WageClaim(
                claimCompany,
                new Money(genos.UnpaidGrossCents),
                new Money(genos.UnpaidNetCents),
                genos.ClaimFirstTick)
            {
                Severance = new Money(genos.SeveranceCents),
                CyclesInArrears = genos.ClaimCycles
            });
        }

        foreach (var genos in state.Genoses)
        {
            if (!genosEntities.TryGetValue(genos.NetworkId, out var entity))
                continue;

            if (genos.RetirementMonthlyCents != 0)
            {
                world!.Add(entity, new RetirementIncome(
                    new Money(genos.RetirementMonthlyCents),
                    genos.RetirementStartedTick,
                    genos.RetirementFund,
                    genos.RetirementMeansTested)
                {
                    Reduced = genos.RetirementReduced
                });
            }

            if (genos.UnemploymentMaxCycles > 0 || genos.UnemploymentBenefitCents != 0)
            {
                world.Add(entity, new UnemploymentRecord(
                    genos.UnemploymentStartedTick,
                    new Money(genos.UnemploymentBenefitCents),
                    genos.UnemploymentMaxCycles,
                    genos.UnemploymentEligible)
                {
                    CyclesClaimed = genos.UnemploymentCyclesClaimed,
                    UnpaidCycles = genos.UnemploymentUnpaidCycles
                });
            }
        }

        foreach (var application in state.Applications)
        {
            if (!genosEntities.TryGetValue(application.ApplicantNetworkId, out var applicant))
                continue;
            if (!postingEntities.TryGetValue(application.PostingNetworkId, out var posting))
                continue;
            companyEntities.TryGetValue(application.CompanyNetworkId, out var company);

            var component = new JobApplication(applicant, posting, application.Position, company, application.MatchScore, application.CreatedTick)
            {
                ApplicationDate = application.ApplicationDate,
                Status = Enum.TryParse<ApplicationStatus>(application.Status, out var status)
                    ? status
                    : ApplicationStatus.Pending
            };
            world!.Create(component);
        }

        foreach (var loan in state.Loans)
        {
            if (!companyEntities.TryGetValue(loan.CompanyNetworkId, out var company))
                continue;
            var model = new Loan
            {
                LoanId = loan.LoanId,
                Company = company,
                CompanyNetworkId = loan.CompanyNetworkId,
                Principal = new Money(loan.PrincipalCents),
                Outstanding = new Money(loan.OutstandingCents),
                AnnualRate = loan.AnnualRate,
                TermCycles = loan.TermCycles,
                CyclesRemaining = loan.CyclesRemaining,
                PaymentPerCycle = new Money(loan.PaymentPerCycleCents),
                MissedPayments = loan.MissedPayments,
                IssuedAtTick = loan.IssuedAtTick,
                State = Enum.TryParse<LoanState>(loan.State, out var loanState)
                    ? loanState
                    : LoanState.Active
            };
            economy!.Loans.Add(model);
        }

        var propertyEntities = new Dictionary<ulong, Entity>();
        var unitEntities = new Dictionary<ulong, Entity>();
        var householdEntities = new Dictionary<ulong, Entity>();

        foreach (var household in state.Households)
        {
            if (!genosEntities.TryGetValue(household.HeadNetworkId, out var head))
                continue;

            var entity = world!.Create(new Household
            {
                Head = head,
                Unit = Entity.Null,
                Tenure = Enum.TryParse<Tenure>(household.Tenure, out var tenure)
                    ? tenure
                    : Tenure.Renter,
                MonthlyRent = new Money(household.MonthlyRentCents),
                MoveInTick = household.MoveInTick,
                ArrearsCycles = household.ArrearsCycles,
                RentArrears = new Money(household.RentArrearsCents),
                UtilityArrears = new Money(household.UtilityArrearsCents),
                Debt = new Money(household.DebtCents),
                LastRentTick = household.LastRentTick,
                LastUtilityTick = household.LastUtilityTick,
                NoticeStage = household.NoticeStage,
                NoticeStartedTick = household.NoticeStartedTick,
                CureDeadlineTick = household.CureDeadlineTick,
                LastMoveTick = household.LastMoveTick,
                OverburdenMonths = household.OverburdenMonths,
                NoUtilities = household.NoUtilities,
                MemberCount = household.MemberCount
            });
            var networkId = new NetworkId(household.NetworkId);
            world.Add(entity, networkId);
            networkIds.AllocateWithValue(entity, networkId);
            householdEntities[household.NetworkId] = entity;
        }

        Entity ResolveHousingOwner(ulong networkId)
        {
            if (networkId == 0)
                return Entity.Null;
            if (companyEntities.TryGetValue(networkId, out var company))
                return company;
            if (householdEntities.TryGetValue(networkId, out var household))
                return household;
            return Entity.Null;
        }

        foreach (var property in state.Properties)
        {
            var entity = world!.Create(new Property(
                property.Name,
                property.District,
                ResolveHousingOwner(property.OwnerNetworkId),
                property.UnitCount,
                property.Condition,
                property.Neighbourhood,
                new Money(property.MonthlyUpkeepCents),
                property.IsShelter));
            var networkId = new NetworkId(property.NetworkId);
            world.Add(entity, networkId);
            networkIds.AllocateWithValue(entity, networkId);
            propertyEntities[property.NetworkId] = entity;
        }

        foreach (var unit in state.HousingUnits)
        {
            if (!propertyEntities.TryGetValue(unit.PropertyNetworkId, out var property))
                continue;

            var entity = world!.Create(new HousingUnit(
                property,
                unit.UnitNumber,
                Enum.TryParse<HousingTier>(unit.Tier, out var tier)
                    ? tier
                    : HousingTier.Basic,
                unit.Capacity,
                new Money(unit.BaseRentCents),
                unit.Condition,
                unit.IsVacant,
                ResolveHousingOwner(unit.OwnerNetworkId),
                new Money(unit.PurchasePriceCents))
            {
                OccupantCount = unit.OccupantCount,
                IsCondemned = unit.IsCondemned
            });
            var networkId = new NetworkId(unit.NetworkId);
            world.Add(entity, networkId);
            networkIds.AllocateWithValue(entity, networkId);
            unitEntities[unit.NetworkId] = entity;
        }

        foreach (var household in state.Households)
        {
            if (!householdEntities.TryGetValue(household.NetworkId, out var entity))
                continue;
            var data = world!.Get<Household>(entity);
            if (household.UnitNetworkId != 0 &&
                unitEntities.TryGetValue(household.UnitNetworkId, out var unit))
                data.Unit = unit;
            world!.Get<Household>(entity) = data;
        }

        foreach (var member in state.HouseholdMembers)
        {
            if (!householdEntities.TryGetValue(member.HouseholdNetworkId, out var household))
                continue;
            if (!genosEntities.TryGetValue(member.GenosNetworkId, out var genos))
                continue;
            if (world!.Has<HouseholdMember>(genos))
                continue;

            world.Add(genos, new HouseholdMember(
                household,
                Enum.TryParse<HouseholdRole>(member.Role, out var role)
                    ? role
                    : HouseholdRole.Other));
        }

        foreach (var persisted in state.Relationships)
        {
            if (!genosEntities.TryGetValue(persisted.FromGenosNetworkId, out var from) ||
                !genosEntities.TryGetValue(persisted.ToGenosNetworkId, out var to))
            {
                // Legacy saves may contain edges whose endpoint was destroyed
                // before the old estate cleanup ran. Prune them instead of
                // blocking startup; unknown kinds/sources still fail below.
                continue;
            }
            if (!Enum.TryParse<RelationshipKind>(persisted.Kind, out var kind))
                throw new InvalidOperationException(
                    $"Relationship {persisted.NetworkId} has unknown kind '{persisted.Kind}'.");
            if (!Enum.TryParse<RelationshipSource>(persisted.Source, out var source))
                throw new InvalidOperationException(
                    $"Relationship {persisted.NetworkId} has unknown source '{persisted.Source}'.");

            var sinceTick = kind == RelationshipKind.ExPartner && persisted.EndedTick is { } endedTick
                ? endedTick
                : persisted.SinceTick;
            var edge = world!.Create(new Relationship
            {
                From = from,
                To = to,
                Kind = kind,
                Source = source,
                SinceTick = sinceTick
            });
            var relationshipNetworkId = new NetworkId(persisted.NetworkId);
            world.Add(edge, relationshipNetworkId);
            networkIds.AllocateWithValue(edge, relationshipNetworkId);
        }

        foreach (var persisted in state.Pregnancies)
        {
            if (!Enum.TryParse<PregnancyStatus>(persisted.Status, out var status))
                throw new InvalidOperationException(
                    $"Pregnancy {persisted.NetworkId} has unknown status '{persisted.Status}'.");
            if (!Enum.TryParse<PregnancySource>(persisted.Source, out var source))
                throw new InvalidOperationException(
                    $"Pregnancy {persisted.NetworkId} has unknown source '{persisted.Source}'.");

            if (!genosEntities.TryGetValue(persisted.CarryingParentNetworkId, out var carrying) ||
                !genosEntities.TryGetValue(persisted.OtherParentNetworkId, out var other))
            {
                // Resolved pregnancies are retained as history. A parent may
                // legitimately have been destroyed since resolution, so drop
                // that history instead of making the whole save unrestorable.
                if (status is PregnancyStatus.Active or PregnancyStatus.ReadyToBirth)
                    throw new InvalidOperationException(
                        $"Active pregnancy {persisted.NetworkId} references a missing parent " +
                        $"({persisted.CarryingParentNetworkId}, {persisted.OtherParentNetworkId}).");
                continue;
            }

            var pregnancy = world!.Create(new Pregnancy
            {
                CarryingParent = carrying,
                OtherParent = other,
                ConceivedTick = persisted.ConceivedTick,
                DueTick = persisted.DueTick,
                RiskBasisPoints = persisted.RiskBasisPoints,
                HealthAtConception = persisted.HealthAtConception,
                Status = status,
                Source = source,
                LastProgressTick = persisted.LastProgressTick,
                ChildrenExpected = Math.Max(1, persisted.ChildrenExpected),
                Complications = persisted.Complications,
                CarePaid = new Money(persisted.CarePaidCents),
                CareArrears = new Money(persisted.CareArrearsCents),
                CareMonths = persisted.CareMonths,
                MissedCareMonths = persisted.MissedCareMonths,
                ResolvedTick = persisted.ResolvedTick
            });
            var pregnancyNetworkId = new NetworkId(persisted.NetworkId);
            world.Add(pregnancy, pregnancyNetworkId);
            networkIds.AllocateWithValue(pregnancy, pregnancyNetworkId);
        }

        foreach (var persisted in state.Trusts)
        {
            if (!genosEntities.TryGetValue(persisted.BeneficiaryNetworkId, out var beneficiary))
                throw new InvalidOperationException(
                    $"Trust {persisted.NetworkId} references a missing beneficiary " +
                    $"{persisted.BeneficiaryNetworkId}.");
            Entity guardian = Entity.Null;
            if (persisted.GuardianNetworkId != 0 &&
                !genosEntities.TryGetValue(persisted.GuardianNetworkId, out guardian))
                throw new InvalidOperationException(
                    $"Trust {persisted.NetworkId} references a missing guardian " +
                    $"{persisted.GuardianNetworkId}.");

            var trust = world!.Create(new TrustAccount
            {
                Balance = new Money(persisted.BalanceCents),
                Beneficiary = beneficiary,
                Guardian = guardian,
                CreatedTick = persisted.CreatedTick,
                ReleaseAgeTicks = persisted.ReleaseAgeTicks,
                SourceGenosNetworkId = persisted.SourceGenosNetworkId
            });
            var trustNetworkId = new NetworkId(persisted.NetworkId);
            world.Add(trust, trustNetworkId);
            networkIds.AllocateWithValue(trust, trustNetworkId);
        }

        foreach (var persisted in state.StateCare)
        {
            if (!genosEntities.TryGetValue(persisted.ChildNetworkId, out var child))
                throw new InvalidOperationException(
                    $"State care row references a missing child {persisted.ChildNetworkId}.");
            world!.Add(child, new StateCare
            {
                SinceTick = persisted.SinceTick,
                CaseWorker = Entity.Null,
                MonthlyCost = new Money(persisted.MonthlyCostCents)
            });
        }

        playerRegistry.Clear();
        foreach (var persisted in state.PlayerProfiles)
        {
            Entity genos = Entity.Null;
            if (persisted.GenosNetworkId != 0 &&
                genosEntities.TryGetValue(persisted.GenosNetworkId, out var resolvedGenos))
                genos = resolvedGenos;

            var profile = playerRegistry.GetOrCreate(persisted.PlayerId, genos, persisted.CreatedTick);
            profile.ContinuationPolicy = Enum.TryParse<PlayerContinuationPolicy>(
                persisted.ContinuationPolicy, ignoreCase: true, out var policy)
                ? policy
                : PlayerContinuationPolicy.Respawn;
            profile.AwaitingContinuation = persisted.AwaitingContinuation || genos == Entity.Null;
            profile.Observer = persisted.Observer;
            profile.CreatedTick = persisted.CreatedTick;
            profile.LastActionTick = persisted.LastActionTick;
            profile.LastSequence = persisted.LastSequence;
            profile.LastGenosNetworkId = persisted.GenosNetworkId;
            profile.LastGenosName = persisted.LastGenosName;
            profile.LastGenosAge = persisted.LastGenosAge;
            profile.LastGenosTraits = persisted.LastGenosTraits;
            profile.LastGenosHouseholdNetworkId = persisted.LastGenosHouseholdNetworkId;
            profile.LastGenosDeathTick = persisted.LastGenosDeathTick;
            profile.PendingRespawnGenosNetworkId = persisted.PendingRespawnGenosNetworkId;

            if (genos != Entity.Null && world!.IsAlive(genos) && !world.Has<Dead>(genos) &&
                !persisted.AwaitingContinuation && !world.Has<PlayerControlled>(genos))
            {
                world.Add(genos, new PlayerControlled(persisted.PlayerId));
            }
        }

        socialGraph.Restore(new Genelife.Social.SocialGraphSnapshot(
            state.SocialEdges.Select(edge => new Genelife.Social.SocialEdge
            {
                FromPlayerId = edge.FromPlayerId,
                ToPlayerId = edge.ToPlayerId,
                Kind = edge.Kind,
                SinceTick = edge.SinceTick,
                Source = edge.Source
            }).ToArray(),
            state.SocialRequests.Select(request => new Genelife.Social.SocialRequest
            {
                Id = request.Id,
                FromPlayerId = request.FromPlayerId,
                ToPlayerId = request.ToPlayerId,
                Kind = request.Kind,
                Status = request.Status,
                CreatedTick = request.CreatedTick,
                ExpiresTick = request.ExpiresTick
            }).ToArray(),
            socialGraph.Reports())
        {
            Restrictions = state.SocialRestrictions.Select(restriction =>
                new Genelife.Social.SocialRestriction(
                    restriction.ActionId,
                    restriction.PlayerId,
                    restriction.UntilTick,
                    restriction.ChatBlocked,
                    restriction.ActivityBlocked,
                    restriction.InvitationsBlocked,
                    restriction.Reason,
                    restriction.CreatedTick)).ToArray()
        });

        socialPrivacy?.Restore(state.SocialSettings.Select(setting =>
            new Genelife.Social.SocialPrivacySetting(
                setting.PlayerId,
                setting.ShowDisplayName,
                setting.AllowNearbyForNonFriends,
                setting.FriendsOnlyMessages)));

        playerRelationships?.RestoreInvitations(state.PlayerRelationshipInvitations
            .Select(invitation => new Genelife.Family.PlayerRelationshipInvitation
            {
                Id = invitation.Id,
                FromPlayerId = invitation.FromPlayerId,
                ToPlayerId = invitation.ToPlayerId,
                Kind = Enum.TryParse<Genelife.Components.Family.FamilyInvitationKind>(
                    invitation.Kind, out var kind) ? kind : Genelife.Components.Family.FamilyInvitationKind.Partnership,
                Status = Enum.TryParse<Genelife.Components.Family.FamilyInvitationStatus>(
                    invitation.Status, out var status) ? status : Genelife.Components.Family.FamilyInvitationStatus.Cancelled,
                CreatedTick = invitation.CreatedTick,
                ExpiresTick = invitation.ExpiresTick
            }));

        foreach (var persisted in state.PlayerLives)
        {
            if (!genosEntities.TryGetValue(persisted.GenosNetworkId, out var genos) || !world!.IsAlive(genos))
                continue;

            if (persisted.HasEmployment)
            {
                Entity office = Entity.Null;
                if (persisted.EmploymentOfficeNetworkId != 0)
                    officeEntities.TryGetValue(persisted.EmploymentOfficeNetworkId, out office);
                if (office == Entity.Null && world.Has<Employee>(genos))
                    office = world.Get<Employee>(genos).Office;

                world.Add(genos, new PlayerEmployment(
                    office,
                    persisted.HiredTick,
                    Enum.TryParse<PlayerEmploymentSource>(persisted.EmploymentSource, out var source)
                        ? source
                        : PlayerEmploymentSource.PlayerApplied)
                {
                    LastAttendedTick = persisted.LastAttendedTick,
                    ConsecutiveMissedShifts = persisted.ConsecutiveMissedShifts,
                    AttendedThisMonth = persisted.AttendedThisMonth
                });
            }

            Entity household = Entity.Null;
            if (persisted.HouseholdNetworkId != 0)
                householdEntities.TryGetValue(persisted.HouseholdNetworkId, out household);
            Entity unit = Entity.Null;
            if (persisted.UnitNetworkId != 0)
                unitEntities.TryGetValue(persisted.UnitNetworkId, out unit);

            if (household != Entity.Null)
            {
                world.Add(genos, new PlayerHousing(
                    household,
                    unit,
                    persisted.LeaseStartTick,
                    new Money(persisted.DepositCents))
                {
                    LeaseActive = persisted.LeaseActive
                });

                if (!world.Has<HouseholdPantry>(household))
                {
                    world.Add(household, new HouseholdPantry
                    {
                        FoodUnits = persisted.FoodUnits,
                        HouseholdGoods = persisted.HouseholdGoods,
                        LastPurchaseTick = persisted.LastPurchaseTick
                    });
                }
            }
            else if (!world.Has<HouseholdPantry>(genos) &&
                     (persisted.FoodUnits != 0 || persisted.HouseholdGoods != 0))
            {
                world.Add(genos, new HouseholdPantry
                {
                    FoodUnits = persisted.FoodUnits,
                    HouseholdGoods = persisted.HouseholdGoods,
                    LastPurchaseTick = persisted.LastPurchaseTick
                });
            }

            if (persisted.JobOfferId != Guid.Empty &&
                postingEntities.TryGetValue(persisted.JobOfferPostingNetworkId, out var posting))
            {
                officeEntities.TryGetValue(persisted.JobOfferOfficeNetworkId, out var offerOffice);
                world.Add(genos, new PlayerJobOffer
                {
                    OfferId = persisted.JobOfferId,
                    Posting = posting,
                    Office = offerOffice,
                    Position = persisted.JobOfferPosition,
                    SalaryPerCycle = new Money(persisted.JobOfferSalaryCents),
                    CreatedTick = persisted.JobOfferCreatedTick,
                    ExpiresTick = persisted.JobOfferExpiresTick
                });
            }

            if (persisted.LeaseOfferId != Guid.Empty &&
                unitEntities.TryGetValue(persisted.LeaseOfferUnitNetworkId, out var offerUnit))
            {
                propertyEntities.TryGetValue(persisted.LeaseOfferPropertyNetworkId, out var offerProperty);
                world.Add(genos, new PlayerLeaseOffer
                {
                    OfferId = persisted.LeaseOfferId,
                    Unit = offerUnit,
                    Property = offerProperty,
                    MonthlyRent = new Money(persisted.LeaseOfferRentCents),
                    CreatedTick = persisted.LeaseOfferCreatedTick,
                    ExpiresTick = persisted.LeaseOfferExpiresTick
                });
            }
        }

        foreach (var persisted in state.FamilyInvitations)
        {
            if (!genosEntities.TryGetValue(persisted.FromGenosNetworkId, out var from) ||
                !genosEntities.TryGetValue(persisted.ToGenosNetworkId, out var to))
                continue;
            if (!Enum.TryParse<FamilyInvitationKind>(persisted.Kind, out var kind) ||
                !Enum.TryParse<FamilyInvitationStatus>(persisted.Status, out var status))
                continue;

            var entity = world!.Create(new FamilyInvitation(
                persisted.Id,
                from,
                to,
                kind,
                persisted.CreatedTick,
                persisted.ExpiresTick)
            {
                Status = status
            });
            if (persisted.NetworkId != 0)
            {
                var invitationId = new NetworkId(persisted.NetworkId);
                world.Add(entity, invitationId);
                networkIds.AllocateWithValue(entity, invitationId);
            }
            else
            {
                world.Add(entity, networkIds.Allocate(entity));
            }
        }

        var utilityNetworkEntities = new Dictionary<ulong, Entity>();
        foreach (var persisted in state.UtilityNetworks)
        {
            var entity = world!.Create(new UtilityNetwork
            {
                Service = Enum.TryParse<UtilityService>(persisted.Service, out var service)
                    ? service
                    : UtilityService.Water,
                Production = Math.Max(0, persisted.Production),
                Capacity = Math.Max(0, persisted.Capacity),
                Load = Math.Max(0, persisted.Load),
                Reserve = Math.Max(0, persisted.Reserve),
                State = Enum.TryParse<UtilityNetworkState>(persisted.State, out var networkState)
                    ? networkState
                    : UtilityNetworkState.Normal
            });
            var networkId = new NetworkId(persisted.NetworkId);
            world.Add(entity, networkId);
            networkIds.AllocateWithValue(entity, networkId);
            utilityNetworkEntities[persisted.NetworkId] = entity;
        }

        foreach (var persisted in state.ServiceLinks)
        {
            Entity building = Entity.Null;
            if (!propertyEntities.TryGetValue(persisted.BuildingNetworkId, out building))
                officeEntities.TryGetValue(persisted.BuildingNetworkId, out building);
            if (building == Entity.Null ||
                !utilityNetworkEntities.TryGetValue(persisted.UtilityNetworkId, out var network) ||
                !Enum.TryParse<UtilityService>(persisted.Service, out var service))
                continue;

            var entity = world!.Create(
                new BuildingServiceLink
                {
                    Network = network,
                    Service = service,
                    Demand = Math.Max(0, persisted.Demand),
                    Connected = persisted.Connected,
                    Priority = persisted.Priority
                },
                new ServiceLinkOwner { Building = building });
            var linkId = persisted.NetworkId != 0
                ? new NetworkId(persisted.NetworkId)
                : networkIds.Allocate(entity);
            world.Add(entity, linkId);
            if (persisted.NetworkId != 0)
                networkIds.AllocateWithValue(entity, linkId);
        }

        foreach (var persisted in state.HouseholdMeters)
        {
            if (!householdEntities.TryGetValue(persisted.HouseholdNetworkId, out var household))
                continue;
            world!.Add(household, new HouseholdMeter
            {
                WaterUsage = Math.Max(0, persisted.WaterUsage),
                ElectricityUsage = Math.Max(0, persisted.ElectricityUsage),
                WaterLevel = Enum.TryParse<ServiceLevel>(persisted.WaterLevel, out var waterLevel)
                    ? waterLevel
                    : ServiceLevel.Full,
                ElectricityLevel = Enum.TryParse<ServiceLevel>(persisted.ElectricityLevel, out var electricityLevel)
                    ? electricityLevel
                    : ServiceLevel.Full,
                Arrears = new Money(persisted.ArrearsCents),
                LastReadingTick = persisted.LastReadingTick,
                ConsecutivePoorMonths = Math.Max(0, persisted.ConsecutivePoorMonths),
                LastCutOffTick = persisted.LastCutOffTick
            });
        }

        foreach (var persisted in state.StoreInventories)
        {
            if (!officeEntities.TryGetValue(persisted.StoreNetworkId, out var store))
                continue;
            var entity = world!.Create(
                new StoreInventory
                {
                    ItemIndex = persisted.ItemIndex,
                    Stock = Math.Max(0, persisted.Stock),
                    CurrentPrice = new Money(persisted.CurrentPriceCents),
                    LastRestockTick = persisted.LastRestockTick
                },
                new StoreStockLink { Store = store });
            var inventoryId = persisted.NetworkId != 0
                ? new NetworkId(persisted.NetworkId)
                : networkIds.Allocate(entity);
            world.Add(entity, inventoryId);
            if (persisted.NetworkId != 0)
                networkIds.AllocateWithValue(entity, inventoryId);
        }

        foreach (var persisted in state.Nutrition)
        {
            if (!genosEntities.TryGetValue(persisted.GenosNetworkId, out var genos))
                continue;
            world!.Add(genos, new NutritionState
            {
                Balance = Math.Clamp(persisted.Balance, -100, 100),
                ConsecutivePoorDays = Math.Max(0, persisted.ConsecutivePoorDays),
                LastMealTick = persisted.LastMealTick
            });
        }

        var consumptionBootstrap = new Genelife.Consumption.UtilityNetworkService(
            world!,
            economy!,
            entity => networkIds.AllocateInfrastructure(entity));
        consumptionBootstrap.EnsureNetworks();
        consumptionBootstrap.EnsureBuildingLinks();
        foreach (var (_, householdEntity) in householdEntities)
        {
            if (!world!.Has<HouseholdMeter>(householdEntity))
                world.Add(householdEntity, new HouseholdMeter
                {
                    WaterLevel = ServiceLevel.Full,
                    ElectricityLevel = ServiceLevel.Full
                });
        }

        var groceryBootstrap = new Genelife.Consumption.GroceryStoreService(
            world!,
            economy!,
            entity => networkIds.AllocateInfrastructure(entity));
        foreach (var (_, officeEntity) in officeEntities)
            groceryBootstrap.EnsureInventory(officeEntity, tick);

        relationshipIndex.Rebuild(world!);
        relationshipCache.Clear();
        pregnancyIndex.Rebuild(world!);

        foreach (var project in state.ConstructionProjects)
        {
            var entity = world!.Create(new ConstructionProject
            {
                ProjectId = project.ProjectId,
                Developer = ResolveHousingOwner(project.DeveloperNetworkId),
                District = project.District,
                Tier = Enum.TryParse<HousingTier>(project.Tier, out var tier)
                    ? tier
                    : HousingTier.Basic,
                Units = project.Units,
                Cost = new Money(project.CostCents),
                PaidToDate = new Money(project.PaidToDateCents),
                MonthsRemaining = project.MonthsRemaining,
                TotalMonths = project.TotalMonths,
                StartedAtTick = project.StartedAtTick
            });
            var networkId = new NetworkId(project.ProjectId);
            world.Add(entity, networkId);
            networkIds.AllocateWithValue(entity, networkId);
        }

        RestorePlacements(state, propertyEntities, officeEntities, schoolEntities);
        EmitMapGenerated(state.Tick);
        EmitAllMapBuildings(state.Tick);
        RebuildMovementRequests();

        economy!.Housing.Rebuild(world!);

        world!.Query(in new QueryDescription().WithAll<ConstructionProject, NetworkId>(),
            (Entity entity, ref ConstructionProject _, ref NetworkId nid) =>
                economy.Housing.AttachNetworkId(entity, nid));

        var market = state.HousingMarket ?? new PersistedHousingMarket();
        economy.Housing.Market.Index = market.Index;
        economy.Housing.Market.LastUpdatedTick = market.LastUpdatedTick;
        economy.Housing.Market.EvictionsThisYear = market.EvictionsThisYear;
        economy.Housing.Market.MovesThisYear = market.MovesThisYear;
        economy.Housing.Market.CompletionsThisYear = market.CompletionsThisYear;
        economy.Housing.Market.RentCollectedThisMonth = new Money(market.RentCollectedThisMonthCents);
        economy.Housing.Market.UtilityCollectedThisMonth = new Money(market.UtilityCollectedThisMonthCents);
        economy.Housing.Market.UpkeepPaidThisMonth = new Money(market.UpkeepPaidThisMonthCents);
        economy.Housing.Market.RentCollectedThisYear = new Money(market.RentCollectedThisYearCents);
        economy.Housing.Market.UtilityCollectedThisYear = new Money(market.UtilityCollectedThisYearCents);
        economy.Housing.Market.UpkeepPaidThisYear = new Money(market.UpkeepPaidThisYearCents);
        foreach (var district in market.Districts)
        {
            economy.Housing.Market.DistrictCapacity[district.Name] = district.Capacity;
            economy.Housing.Market.DistrictUnits[district.Name] = district.Units;
        }

        foreach (var snapshot in state.HousingMetricHistory)
        {
            economy.Housing.MetricHistory.Add(new HousingSnapshot(
                snapshot.Tick,
                snapshot.Year,
                snapshot.Properties,
                snapshot.Units,
                snapshot.OccupiedUnits,
                snapshot.VacantUnits,
                snapshot.ShelterBeds,
                snapshot.ShelteredHouseholds,
                snapshot.HomelessHouseholds,
                snapshot.OvercrowdedUnits,
                snapshot.UnitsBelowCondition,
                snapshot.VacancyRate,
                snapshot.RentIndex,
                new Money(snapshot.RentRollCents),
                new Money(snapshot.RentCollectedCents),
                new Money(snapshot.RentArrearsCents),
                new Money(snapshot.UtilityArrearsCents),
                new Money(snapshot.UpkeepPaidCents),
                snapshot.EvictionsThisYear,
                snapshot.ConstructionUnits,
                snapshot.MedianRentBurden,
                snapshot.ShelterOccupancy));
        }

        if (!state.HousingMigrated && state.Households.Count == 0)
        {
            var assigner = new HouseholdAssigner(world!, networkIds, economy);
            assigner.AssignExistingHomeless(state.RandomSeed, state.Tick);
        }

        economy.Life.Immigration.TargetPopulation = state.Immigration.TargetPopulation;
        economy.Life.Immigration.Enabled = state.Immigration.Enabled;
        economy.Life.ImmigrationState.ArrivalsThisYear = state.Immigration.ArrivalsThisYear;
        economy.Life.ImmigrationState.ArrivalBudget = state.Immigration.ArrivalBudget;
        economy.Life.ImmigrationState.Year = state.Immigration.Year;
        economy.Life.ImmigrationState.CancelledThisYear = state.Immigration.CancelledThisYear;
        economy.Life.ImmigrationState.Paused = state.Immigration.Paused;
        foreach (var pending in state.Immigration.Pending)
        {
            economy.Life.ImmigrationState.Pending.Add(new PendingArrival
            {
                Name = pending.Name,
                Age = pending.Age,
                QueuedTick = pending.QueuedTick,
                ExpiresTick = pending.ExpiresTick,
                Profile = new SkillProfile
                {
                    Programming = pending.SkillProgramming,
                    Art = pending.SkillArt,
                    Cooking = pending.SkillCooking,
                    Medical = pending.SkillMedical,
                    Engineering = pending.SkillEngineering,
                    Sales = pending.SkillSales
                }
            });
        }

        foreach (var row in state.MortalityLog)
        {
            economy.Life.MortalityLog.Add(new MortalityRecord(
                row.Tick,
                row.GenosNetworkId,
                row.Name,
                row.Age,
                Enum.TryParse<DeathCause>(row.Cause, out var deathCause) ? deathCause : DeathCause.Other,
                row.Wealth));
        }

        foreach (var row in state.LifecycleMetricHistory)
        {
            economy.Life.MetricHistory.Add(new PopulationSnapshot(
                row.Tick,
                row.Year,
                row.Total,
                row.Education,
                row.Work,
                row.Retirement,
                row.Elderly,
                row.StudentsEnrolled,
                row.GraduatesThisYear,
                row.Employed,
                row.Unemployed,
                row.RetiredThisYear,
                row.DeathsThisYear,
                row.ArrivalsThisYear,
                row.AverageAge,
                row.MedianAge,
                row.AverageHealth,
                row.AverageAgeAtDeath,
                row.LifeExpectancy,
                row.PensionReplacementRate,
                row.PensionFundingRatio,
                row.WorkingAgeShare,
                row.OldAgeDependencyRatio,
                row.PyramidBuckets,
                row.DeathCauses.Select(cause => new DeathCauseCount(cause.Cause, cause.Count)).ToList(),
                row.BirthsThisYear,
                row.BirthRate,
                row.NaturalChange,
                row.NetMigration,
                row.ReplacementRate,
                row.Children,
                row.ChildrenUnderSchoolAge,
                row.AverageHouseholdSize,
                row.Orphans,
                row.StateCareChildren,
                row.GuardianCoverage,
                new Money(row.MinorTrustTotalCents),
                new Money(row.InheritancePaidCents),
                new Money(row.TrustReleasedCents)));
        }

        if (!state.LifecycleMigrated)
        {
            foreach (var genos in state.Genoses)
            {
                if (!genosEntities.TryGetValue(genos.NetworkId, out var entity) || genos.IsDead)
                    continue;

                var stage = economy.Life.Policy.StageFor(genos.Age);
                if (stage != LifeStage.Work && world!.Has<Employee>(entity))
                {
                    LifeSystemHelpers.RemoveEmployment(
                        world,
                        employmentIndex!,
                        economy,
                        entity,
                        state.Tick);
                }

                if (stage != LifeStage.Work && world.Has<JobSeeker>(entity))
                    world.Remove<JobSeeker>(entity);
                if (stage != LifeStage.Work && world.Has<UnemploymentRecord>(entity))
                    world.Remove<UnemploymentRecord>(entity);

                if (stage is LifeStage.Retirement or LifeStage.Elderly &&
                    !world.Has<RetirementIncome>(entity))
                {
                    var account = world.Has<PensionAccount>(entity)
                        ? world.Get<PensionAccount>(entity)
                        : default;
                    var (pension, meansTested) = economy.Life.Pensions.EntitlementFor(
                        account,
                        economy.Life.Policy);
                    world.Add(entity, new RetirementIncome(
                        pension,
                        state.Tick,
                        meansTested ? "means-tested" : "statement",
                        meansTested));
                }

                if (stage == LifeStage.Work && !world.Has<Employee>(entity) &&
                    !world.Has<JobSeeker>(entity))
                {
                    var profile = world.Has<SkillProfile>(entity)
                        ? world.Get<SkillProfile>(entity)
                        : new SkillProfile();
                    world.Add(entity, new JobSeeker(
                        true,
                        profile.ToMask(),
                        economy.Life.Careers.SalaryForSkills(profile.Total)));
                }
            }
        }

        var estateRequests = new List<EstateRequest>();
        var queuedDeaths = new HashSet<ulong>();
        foreach (var row in state.EstateQueue)
        {
            if (!genosEntities.TryGetValue(row.GenosNetworkId, out var deadGenos) ||
                !world!.IsAlive(deadGenos))
                continue;

            Entity household = Entity.Null;
            Entity unit = Entity.Null;
            Entity ownedUnit = Entity.Null;
            if (row.HouseholdNetworkId != 0)
                householdEntities.TryGetValue(row.HouseholdNetworkId, out household);
            if (row.UnitNetworkId != 0)
                unitEntities.TryGetValue(row.UnitNetworkId, out unit);
            if (row.OwnedUnitNetworkId != 0)
                unitEntities.TryGetValue(row.OwnedUnitNetworkId, out ownedUnit);

            var heirs = new List<Entity>();
            foreach (var heirId in row.Heirs)
            {
                if (genosEntities.TryGetValue(heirId, out var heir) && world.IsAlive(heir))
                    heirs.Add(heir);
            }

            estateRequests.Add(new EstateRequest
            {
                Genos = deadGenos,
                Household = household,
                Unit = unit,
                OwnedUnit = ownedUnit,
                Tick = row.Tick,
                Name = row.Name,
                GenosNetworkId = row.GenosNetworkId,
                Age = row.Age,
                Cause = Enum.TryParse<DeathCause>(row.Cause, out var estateCause)
                    ? estateCause
                    : DeathCause.Other,
                Heirs = heirs,
                HouseholdRentArrears = row.HouseholdRentArrears,
                HouseholdUtilityArrears = row.HouseholdUtilityArrears
            });
            queuedDeaths.Add(row.GenosNetworkId);
        }

        foreach (var genos in state.Genoses.Where(genos => genos.IsDead))
        {
            if (queuedDeaths.Contains(genos.NetworkId) ||
                !genosEntities.TryGetValue(genos.NetworkId, out var deadGenos) ||
                !world!.IsAlive(deadGenos))
                continue;

            economy.Life.DeathQueue.Add(deadGenos);
        }

        if (economy.Life.DeathQueue.Count > 0)
            new DeathProcessingSystem(
                world!,
                economy,
                relationships: relationshipService,
                relationshipIndex: relationshipIndex,
                guardianship: guardianshipService,
                inheritanceOptions: inheritanceOptions,
                trusts: trustService,
                pregnancies: pregnancyService).Update(state.Tick);

        economy.Life.EstateQueue.AddRange(estateRequests);
        if (economy.Life.EstateQueue.Count > 0)
            new EstateSettlementSystem(
                world!,
                economy,
                relationshipIndex: relationshipIndex,
                relationshipService: relationshipService,
                inheritanceOptions: inheritanceOptions,
                trusts: trustService).Update(state.Tick);

        foreach (var genos in state.Genoses.Where(genos => genos.IsDead))
        {
            if (genosEntities.TryGetValue(genos.NetworkId, out var deadGenos) && world!.IsAlive(deadGenos))
                economy.Life.QueueDestroy(deadGenos, restoredTick + 1);
        }

        economy.Life.Index.Rebuild(world!);

        if (state.LifecycleMigrated)
            new StageProgressionSystem(world!, economy).Update(state.Tick, clock);

        economy.Life.Index.Rebuild(world!);

        world!.Query(in new QueryDescription().WithAll<Alive, Lifecycle>().WithNone<Dead>(),
            (Entity entity, ref Alive alive, ref Lifecycle lifecycle) =>
            {
                if (lifecycle.Stage != economy.Life.Policy.StageFor(alive.Age))
                    throw new InvalidOperationException(
                        "Lifecycle restore mismatch for genos " +
                        $"{GetNetworkId(world!, entity)}: {lifecycle.Stage} at age {alive.Age}");
            });

        state.LifecycleMigrated = true;

        var lifecycleIssues = LifecycleInvariants.Verify(world!, economy.Life.Policy);
        if (lifecycleIssues.Count > 0)
            throw new InvalidOperationException("Lifecycle restore validation failed: " +
                                                string.Join("; ", lifecycleIssues));

        var issues = economy.Housing.Verify();
        if (issues.Count > 0)
            throw new InvalidOperationException(
                "Housing restore verification failed: " + string.Join("; ", issues.Take(10)));

        state.HousingMigrated = true;

        economy!.Government.Balance = new Money(state.Fiscal.GovernmentBalanceCents);
        economy.Government.IncomeTaxCollected = new Money(state.Fiscal.IncomeTaxCollectedCents);
        economy.Government.CorporateTaxCollected = new Money(state.Fiscal.CorporateTaxCollectedCents);
        economy.Government.BenefitsPaid = new Money(state.Fiscal.BenefitsPaidCents);
        economy.Government.OfficeCostsCollected = new Money(state.Fiscal.OfficeCostsCollectedCents);
        economy.Pension.Balance = new Money(state.Fiscal.PensionBalanceCents);
        economy.Pension.ContributionsThisCycle = new Money(state.Fiscal.PensionContributionsCents);
        economy.Bank.Balance = new Money(state.Fiscal.BankBalanceCents);
        economy.Bank.InterestPool = new Money(state.Fiscal.BankInterestPoolCents);
        economy.WagesPaidThisYear = new Money(state.Fiscal.WagesPaidThisYearCents);
        economy.RevenueThisYear = new Money(state.Fiscal.RevenueThisYearCents);
        economy.TaxThisYear = new Money(state.Fiscal.TaxThisYearCents);
        economy.BasicIncomeThisYear = new Money(state.Fiscal.BasicIncomeThisYearCents);
        economy.ConsumptionThisYear = new Money(state.Fiscal.ConsumptionThisYearCents);
        economy.CompaniesFailedThisYear = state.Fiscal.CompaniesFailedThisYear;

        foreach (var snapshot in state.MetricHistory)
        {
            economy!.MetricHistory.Add(new Genelife.Economy.EconomySnapshot(
                snapshot.Tick,
                snapshot.Year,
                new Money(snapshot.HouseholdCashCents),
                new Money(snapshot.HouseholdSavingsCents),
                new Money(snapshot.CompanyCashCents),
                new Money(snapshot.CompanyDebtCents),
                new Money(snapshot.PensionFundCents),
                new Money(snapshot.GovernmentFundCents),
                new Money(snapshot.BankFundsCents),
                new Money(snapshot.TotalMoneySupplyCents),
                new Money(snapshot.WagesPaidCents),
                new Money(snapshot.RevenueCents),
                new Money(snapshot.TaxCents),
                new Money(snapshot.BasicIncomeCents),
                new Money(snapshot.ArrearsCents),
                snapshot.UnemploymentRate,
                snapshot.VacancyRate,
                snapshot.WageShare,
                snapshot.ProfitShare,
                snapshot.Gini,
                snapshot.HomelessHouseholds,
                snapshot.BankruptCompanies,
                snapshot.CompanyFailureRate));
        }

        foreach (var pending in state.PendingRevenue)
        {
            var amount = new Money(pending.AmountCents);
            if (companyEntities.TryGetValue(pending.CompanyNetworkId, out var company))
            {
                economy.BookRevenue(company, pending.Category, pending.GenosNetworkId, amount, pending.Tick);
            }
            else
            {
                economy.Government.Balance += amount;
            }
        }

        tick = state.Tick;

        if (!state.BalanceBackfilled)
            BackfillBalanceStock(state, tick);

        // A load starts with NOBODY connected: every restored player-owned genos
        // is absent until its owner logs in (MarkPlayerConnected, which also drops
        // PlayerPresenceSystem's derived marker). Without this the marker would
        // only ever appear on a disconnect, so a restart left every offline
        // player decaying and undecided — the bug this rule fixes.
        EstablishAbsenceForLoadedPlayers();
    }

    // ==== helpers that only the restore path used; they moved with it ====

    private TileCoord ResolveRestoredTile(PersistedGenos genos)
    {
        if (mapContext is null)
            return new TileCoord(genos.TileX, genos.TileY);

        var tile = genos.HasTilePosition
            ? new TileCoord(genos.TileX, genos.TileY)
            : mapContext.Options.ToTile(genos.X, genos.Y);

        if (!mapContext.Options.Bounds.Contains(tile) || !mapContext.Map.IsWalkable(tile))
            tile = MapSpawner.FindSpawn(mapContext, genos.NetworkId);

        return tile;
    }

    private void RestorePlacements(
        PersistedWorldState state,
        Dictionary<ulong, Entity> properties,
        Dictionary<ulong, Entity> offices,
        Dictionary<ulong, Entity> schools)
    {
        if (mapContext is null || world is null)
            return;

        var entities = new Dictionary<ulong, Entity>();
        foreach (var pair in properties)
            entities[pair.Key] = pair.Value;
        foreach (var pair in offices)
            entities[pair.Key] = pair.Value;
        foreach (var pair in schools)
            entities[pair.Key] = pair.Value;

        foreach (var persisted in state.Placements)
        {
            if (!entities.TryGetValue(persisted.NetworkId, out var entity) || !world.IsAlive(entity))
                continue;
            if (world.Has<Placement>(entity))
                continue;

            var kind = Enum.TryParse<BuildingKind>(persisted.Kind, out var parsedKind)
                ? parsedKind
                : BuildingKind.Residential;
            var placement = new Placement(
                new TileCoord(persisted.X, persisted.Y),
                new Footprint(persisted.Width, persisted.Height),
                new TileCoord(persisted.EntryX, persisted.EntryY),
                kind,
                persisted.Rotation);

            var result = mapContext.Placement.RestorePlacement(
                entity,
                new NetworkId(persisted.NetworkId),
                placement);
            if (!result.Success)
                throw new InvalidOperationException(
                    $"Map restore rejected building {persisted.NetworkId}: {result.Error} {result.Message}");
        }

        foreach (var pair in entities.OrderBy(pair => pair.Key))
        {
            var entity = pair.Value;
            if (!world.IsAlive(entity) || world.Has<Placement>(entity))
                continue;

            var networkId = new NetworkId(pair.Key);
            BuildingKind kind;
            Footprint footprint;
            string district;

            if (world.Has<Property>(entity))
            {
                var property = world.Get<Property>(entity);
                kind = property.IsShelter ? BuildingKind.Civic : BuildingKind.Residential;
                footprint = BuildingFootprints.ForProperty(property.UnitCount, property.IsShelter);
                district = property.District;
            }
            else if (world.Has<Office>(entity))
            {
                var office = world.Get<Office>(entity);
                kind = BuildingKind.Office;
                footprint = BuildingFootprints.ForOffice(office.Capacity);
                district = "Central";
            }
            else if (world.Has<School>(entity))
            {
                var school = world.Get<School>(entity);
                kind = BuildingKind.School;
                footprint = BuildingFootprints.ForSchool(school.Capacity);
                district = school.District;
            }
            else
            {
                continue;
            }

            var result = mapContext.Placement.TryPlace(entity, networkId, kind, footprint, district);
            if (!result.Success)
                throw new InvalidOperationException(
                    $"Map migration could not place building {pair.Key}: {result.Error} {result.Message}");
        }

        var issues = mapContext.Map.Reconcile(world);
        if (issues.Count > 0)
            throw new InvalidOperationException(
                "Map restore verification failed: " +
                string.Join("; ", issues.Take(10).Select(issue => $"{issue.Code}: {issue.Message}")));
    }

    /// <summary>
    /// Marks every player-owned genos absent at the end of a world load. Nobody is
    /// connected during a load, so this is the correct initial state, and it is
    /// established here rather than waiting for the first tick so the marker is
    /// already correct before any system runs. <c>MarkPlayerConnected</c> clears it
    /// on login (and <see cref="PlayerPresenceSystem"/> keeps it in step afterwards).
    ///
    /// This is the fix for the load/reset case: without it, a genos was only ever
    /// marked on a disconnect, so a server restart left every offline player's genos
    /// decaying and undecided — exactly the state the offline-continuity rule exists
    /// to prevent.
    /// </summary>
    private void EstablishAbsenceForLoadedPlayers()
    {
        if (world is null)
            return;

        var owned = new List<Entity>();
        world.Query(in PlayerOwnedQuery, (Entity entity, ref PlayerControlled _) => owned.Add(entity));

        foreach (var entity in owned)
        {
            if (!world.IsAlive(entity) || !world.Has<PlayerControlled>(entity))
                continue;

            if (string.IsNullOrWhiteSpace(world.Get<PlayerControlled>(entity).PlayerId))
                continue;

            if (!world.Has<Absent>(entity))
                world.Add(entity, new Absent(tick));
        }
    }

    /// <summary>
    /// One-time migration for saves created before the 2026-11 balance pass.
    /// New saves are captured with <see cref="PersistedWorldState.BalanceBackfilled"/>
    /// set, so this only runs for legacy snapshots.
    /// </summary>
    private void BackfillBalanceStock(PersistedWorldState state, long tick)
    {
        var living = economy!.Life.Index.TotalLiving;
        var pensionSeed = economy.Options.SeededPensionFundPerGenos * living;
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
                "restore.pension.backfill");
        }

        var companies = new List<Entity>();
        world!.Query(in new QueryDescription().WithAll<CompanyName, NetworkId>(),
            (Entity entity, ref CompanyName _, ref NetworkId _) => companies.Add(entity));
        companies.Sort((a, b) =>
        {
            var hasA = networkIdsState.TryGetNetworkId(a, out var idA);
            var hasB = networkIdsState.TryGetNetworkId(b, out var idB);
            if (hasA && hasB)
                return idA.Value.CompareTo(idB.Value);
            return a.Id.CompareTo(b.Id);
        });

        var companyOwnedProperties = 0;
        world!.Query(in new QueryDescription().WithAll<Property>(),
            (ref Property property) =>
            {
                if (property.Owner != Entity.Null)
                    companyOwnedProperties++;
            });

        if (companyOwnedProperties == 0 && companies.Count > 0)
        {
            var basicProperties = new List<Entity>();
            world!.Query(in new QueryDescription().WithAll<Property>(),
                (Entity entity, ref Property property) =>
                {
                    if (property.Owner == Entity.Null && !property.IsShelter &&
                        property.Name.Contains("Basic", StringComparison.OrdinalIgnoreCase))
                        basicProperties.Add(entity);
                });

            for (var i = 0; i < basicProperties.Count; i++)
            {
                var owner = companies[i % companies.Count];
                economy.Housing.SetPropertyOwner(basicProperties[i], owner);
                var data = world!.Get<Property>(basicProperties[i]);
                data.Owner = owner;
                world.Get<Property>(basicProperties[i]) = data;
            }
        }

        // Legacy saves keep the old 2-company stock. Run one growth year now;
        // subsequent years are handled by the registered JobGrowthSystem.
        new JobGrowthSystem(world!, networkIdsState, economy, employmentIndex!, mapContext).Update(tick);

        state.BalanceBackfilled = true;
    }
}
