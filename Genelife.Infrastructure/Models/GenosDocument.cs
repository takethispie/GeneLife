using Genelife.Api.DTOs;

namespace Genelife.Api.Models;

public class GenosDocument
{
    public Guid Id { get; set; }
    public long NetworkId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Age { get; set; }
    public float Hunger { get; set; }
    public float Energy { get; set; }
    public float Hygiene { get; set; }
    public float Bladder { get; set; }
    public string CurrentAction { get; set; } = string.Empty;
    public float ActionTimeRemaining { get; set; }
    public bool IsPlayerControlled { get; set; }
    public string? PlayerId { get; set; }
    public string Stage { get; set; } = string.Empty;
    public float Health { get; set; } = 100f;
    public float SkillTotal { get; set; }
    public string Seniority { get; set; } = string.Empty;
    public byte? SkinTone { get; set; }
    public byte? FaceShape { get; set; }
    public byte? HairColor { get; set; }
    public byte? HairStyle { get; set; }
    public byte? EyeColor { get; set; }
    public byte? BodyFrame { get; set; }
    public byte? HeightScale { get; set; }
    public byte? AgeBand { get; set; }
    public byte? Expression { get; set; }
    public byte? AppearanceVersion { get; set; }
    public long HouseholdNetworkId { get; set; }
    public long HousingUnitNetworkId { get; set; }
    public string Tenure { get; set; } = string.Empty;
    public string HousingTier { get; set; } = string.Empty;
    public long HousingBuildingNetworkId { get; set; }
    public long WorkplaceBuildingNetworkId { get; set; }
    public string? JobPosition { get; set; }
    public string? HousingUnitNumber { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public int TileX { get; set; }
    public int TileY { get; set; }

    // ---- the 600-tick checkpoint's volatile components (P1b) -------------------------------------
    // Folded from WorldCheckpoint, which is the ONLY carrier of these values: they are recomputed every
    // tick, so no fact states them and no replay can derive them. A document is current to within 600
    // ticks (docs/plans/event-sourced-world-state.md §3.3), and CheckpointTick is the tick it is current
    // as of - the loader uses it to tell a document with checkpointed values from one without.

    /// <summary>True when the genos has a <c>TilePosition</c>; false means "no tile", not "tile 0,0".</summary>
    public bool HasTilePosition { get; set; }

    /// <summary>The interpolated point between the move's from-tile and to-tile, or 0 when not moving.</summary>
    public float SubTileX { get; set; }
    public float SubTileY { get; set; }

    public bool HasMoveTarget { get; set; }
    public int MoveTargetX { get; set; }
    public int MoveTargetY { get; set; }
    public int MoveFromX { get; set; }
    public int MoveFromY { get; set; }
    public int MoveToX { get; set; }
    public int MoveToY { get; set; }
    public float MoveProgress { get; set; }
    public bool IsMoving { get; set; }

    /// <summary>The tick of the last <c>WorldCheckpoint</c> folded onto this document; 0 means never.</summary>
    public long CheckpointTick { get; set; }

    // ---- the genos residuals (P1c) ---------------------------------------------------------------
    // Every column below is folded from a fact, and together they are what lets the loader build a genos
    // from its document and the checkpoint alone instead of from the world snapshot
    // (docs/plans/event-sourced-world-state.md §5, P1c). Each group says which fact carries it.

    // traits and appearance: `GenosCreated` / `BirthRecorded`, which state the trait set the genos was
    // generated with, and `AppearanceMigrated` / `AppearanceVersionChanged` for the legacy migration.
    // TraitsMigrated is false for a document whose creation fact predates P1c: the restore then derives
    // traits deterministically from the world seed and the network id, exactly as its migration path did.
    public bool TraitsMigrated { get; set; }
    public int Sex { get; set; }
    public int Temperament { get; set; }
    public int Aptitude { get; set; }
    public int Morphotype { get; set; }
    public int Handedness { get; set; }
    public int HeightPotential { get; set; }
    public int EyeColorTrait { get; set; }
    public int HairColorTrait { get; set; }
    public int SkinToneTrait { get; set; }
    public int FaceShapeTrait { get; set; }
    public bool AppearanceMigrated { get; set; }

    // birth linkage: `BirthRecorded` (the pregnancy it came from and the tick it was born at).
    public long BirthPregnancyNetworkId { get; set; }
    public long BirthTick { get; set; }

    // lifecycle: `GenosAged` (age, age ticks, last aged tick), `LifeStageChanged` (stage, stage-entered
    // tick, cause), `MaxAgeReached` (the flag) and `GenosDied` (the death marker).
    public long AgeTicks { get; set; }
    public long StageEnteredTick { get; set; }
    public string StageCause { get; set; } = "AgedUp";
    public long LastAgedTick { get; set; }
    public bool MaxAgeFlagged { get; set; }
    public bool IsDead { get; set; }
    public long DeathTick { get; set; }
    public string DeathCause { get; set; } = "Other";

    // health, beyond the `Health` column above: `HealthDeclined` states the decline rate,
    // `HealthRestored` / `MedicalCarePurchased` the last care tick. ChronicConditions is declared here
    // because nothing ever changes it (the component's own default is 0): folding it would fold nothing.
    public float HealthDeclineRate { get; set; }
    public long HealthLastCareTick { get; set; }
    public int ChronicConditions { get; set; }

    // skills and schooling: `SchoolingRecorded` (the whole profile, the months attended and the
    // attendance) plus `StudentEnrolled` / `StudentUnenrolled` for the enrolment edge.
    public float SkillProgramming { get; set; }
    public float SkillArt { get; set; }
    public float SkillCooking { get; set; }
    public float SkillMedical { get; set; }
    public float SkillEngineering { get; set; }
    public float SkillSales { get; set; }
    public long EnrollmentSchoolNetworkId { get; set; }
    public float EnrollmentAttendance { get; set; }
    public int EnrollmentMonths { get; set; }
    public bool IsUnenrolled { get; set; }

    // wallet and savings: the ledger (`LedgerEntryRecorded`, written for every money transfer — P1c wires
    // the ledger's sink to the event stream) and the savings facts (`SavingsDeposited`,
    // `SavingsWithdrawn`, `SavingsInterestPaid`). Money is a fold of transfers, never a checkpoint:
    // it has to be exact where needs are allowed to be 600 ticks stale (§3.3).
    public bool HasWallet { get; set; }
    public long WalletCents { get; set; }
    public long SavingsCents { get; set; }

    // consumption: `ConsumptionRecorded`, the cycle's standing for this genos.
    public long UnmetDemandCents { get; set; }
    public long LastCycleSpentCents { get; set; }
    public long ConsumptionLifetimeCents { get; set; }

    // pension: `PensionAccrued` (both contributions and the contributing cycles).
    public long PensionEmployeeCents { get; set; }
    public long PensionEmployerCents { get; set; }
    public int PensionCycles { get; set; }

    // employment: `EmployeeHired` (employer, office, position, salary, seniority, hired tick),
    // `PromotionGranted` / `DemotionApplied` / `SalaryAdjusted` (seniority and pay changes),
    // `EmployeeFired` / `EmployeeResigned` / `EmployeeRetired` (the end), and `AttendanceRecorded` /
    // `PerformanceReview` / `EmployeeWarned` for the review counters.
    public long EmployerNetworkId { get; set; }
    public long OfficeNetworkId { get; set; }
    public string Position { get; set; } = string.Empty;
    public long SalaryCents { get; set; }
    public long HiredAtTick { get; set; }
    public long WagePaidDay { get; set; }
    public float EmploymentAttendance { get; set; } = 1f;
    public float EmploymentPerformance { get; set; } = 0.5f;
    public int EmploymentTenureCycles { get; set; }
    public int EmploymentWarnings { get; set; }
    public int EmploymentShiftsCompleted { get; set; }
    public int EmploymentShiftsExpected { get; set; }
    public int EmploymentInterruptions { get; set; }
    public int EmploymentConsecutiveLowMonths { get; set; }
    public int EmploymentHighPerformanceMonths { get; set; }
    public long EmploymentLastReviewTick { get; set; }

    // the open shift, folded from the checkpoint: ShiftStarted/ShiftEnded are never persisted, so this is
    // the only carrier <c>WorkSchedule</c>'s live state can have.
    public bool IsAtWork { get; set; }
    public int ShiftTicksRemaining { get; set; }
    public long LastShiftStartTick { get; set; }
    public long LastShiftEndTick { get; set; }

    // the claim an ended employment leaves behind: `WagesDeferred` accumulates the unpaid amounts,
    // `WageArrearsSettled` releases them, `EmployeeFired` carries the severance that could not be paid.
    public long ClaimCompanyNetworkId { get; set; }
    public long UnpaidGrossCents { get; set; }
    public long UnpaidNetCents { get; set; }
    public long SeveranceCents { get; set; }
    public int ClaimCycles { get; set; }
    public long ClaimFirstTick { get; set; }

    // retirement and unemployment: `Retired`, `PensionReduced`, `UnemploymentStarted`, `BenefitPaid`,
    // `BenefitExhausted`, `UnemploymentEnded`.
    public long RetirementMonthlyCents { get; set; }
    public long RetirementStartedTick { get; set; }
    public bool RetirementReduced { get; set; }
    public bool RetirementMeansTested { get; set; }
    public string RetirementFund { get; set; } = "pension";
    public long UnemploymentStartedTick { get; set; }
    public long UnemploymentBenefitCents { get; set; }
    public int UnemploymentCyclesClaimed { get; set; }
    public int UnemploymentMaxCycles { get; set; }
    public bool UnemploymentEligible { get; set; }
    public int UnemploymentUnpaidCycles { get; set; }

    // job seeking: `JobSearchStateChanged`, plus `StudentGraduated` (which states the wanted salary).
    public bool IsLookingForWork { get; set; }
    public long DesiredSalaryCents { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public GenosStatus ToGenosStatus()
    {
        return new GenosStatus
        {
            NetworkId = (ulong)NetworkId,
            Name = Name,
            Age = Age,
            IsPlayerControlled = IsPlayerControlled,
            Hunger = MathF.Round(Hunger, 1),
            Energy = MathF.Round(Energy, 1),
            Hygiene = MathF.Round(Hygiene, 1),
            Bladder = MathF.Round(Bladder, 1),
            CurrentAction = CurrentAction,
            TimeRemaining = MathF.Round(ActionTimeRemaining, 2),
            X = X,
            Y = Y,
            TileX = TileX,
            TileY = TileY,
            HouseholdNetworkId = HouseholdNetworkId == 0 ? null : (ulong)HouseholdNetworkId,
            HousingUnitNetworkId = HousingUnitNetworkId == 0 ? null : (ulong)HousingUnitNetworkId,
            HousingBuildingNetworkId = HousingBuildingNetworkId == 0 ? null : (ulong)HousingBuildingNetworkId,
            WorkplaceBuildingNetworkId = WorkplaceBuildingNetworkId == 0 ? null : (ulong)WorkplaceBuildingNetworkId,
            JobPosition = JobPosition,
            HousingUnitNumber = HousingUnitNumber,
            Tenure = Tenure,
            HousingTier = HousingTier,
            Homeless = HousingUnitNetworkId == 0,
            Stage = Stage,
            Health = (decimal)MathF.Round(Health, 1),
            TopSkill = string.Empty,
            Seniority = Seniority,
            Appearance = SkinTone is null ? null : new AppearanceDto
            {
                SkinTone = SkinTone.Value,
                FaceShape = FaceShape ?? 0,
                HairColor = HairColor ?? 0,
                HairStyle = HairStyle ?? 0,
                EyeColor = EyeColor ?? 0,
                BodyFrame = BodyFrame ?? 0,
                HeightScale = HeightScale ?? 0,
                AgeBand = AgeBand ?? 0,
                Expression = Expression ?? 0,
                AppearanceVersion = AppearanceVersion ?? 1
            }
        };
    }
}