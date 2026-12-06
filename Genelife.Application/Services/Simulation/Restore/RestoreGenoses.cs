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

/// <summary>The genoses themselves: identity, lifecycle, health, wealth, traits and the death marker.</summary>
internal sealed class RestoreGenoses : RestoreStep
{
    public RestoreGenoses(SimulationEngine engine, RestoredWorld restored) : base(engine, restored)
    {
    }

    /// <summary>Applies this step; the caller holds the world write lock.</summary>
    public void Apply()
    {
        var state = Restored.State;
        var entities = Restored.Entities;
        var networkIds = Restored.NetworkIds;
        var genosEntities = Restored.Genoses;
        var companyEntities = Restored.Companies;
        var officeEntities = Restored.Offices;
        var schoolEntities = Restored.Schools;

        foreach (var genos in entities.Genoses)
        {
            var stage = Enum.TryParse<LifeStage>(genos.Stage, out var savedStage)
                ? savedStage
                : LifecycleClassifier.Classify(genos.Age, economy.Life.Policy);
            var ageTicks = genos.AgeTicks > 0
                ? genos.AgeTicks
                : LifecycleFactory.Create(genos.Age, state.Tick, clock, economy.Life.Policy, genos.NetworkId.GetHashCode()).AgeTicks;
            var cause = Enum.TryParse<StageTransitionCause>(genos.StageCause, out var savedCause)
                ? savedCause
                : StageTransitionCause.Restored;
            var lastAgedTick = !state.LifecycleMigrated && genos.LastAgedTick == 0
                ? state.Tick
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
                    genos.DeathTick == 0 ? state.Tick : genos.DeathTick,
                    Enum.TryParse<DeathCause>(genos.DeathCause, out var deathCause) ? deathCause : DeathCause.Other));
            }
        }

        foreach (var genos in entities.Genoses)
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

        foreach (var genos in entities.Genoses)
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

        foreach (var genos in entities.Genoses)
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
    }
}
