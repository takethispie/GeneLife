using Genelife.Api.Models;
using Genelife.Components.Finance;
using Genelife.Life;
using Genelife.Messages.Events;
using Marten;

namespace Genelife.Api.Projections;

/// <summary>
/// The genos residuals (P1c, <c>docs/plans/event-sourced-world-state.md</c> §5): what a genos is beyond its
/// needs and its position — traits and appearance, birth linkage, lifecycle, health, schooling, wallet and
/// savings, consumption, pension, employment, the claim an ended employment leaves, retirement and
/// unemployment, and the job search. Every handler here folds a <b>fact that already exists</b> or one this
/// phase added, and the columns it writes are what <c>WorldRestoreService</c> reads to build the genos
/// without the world snapshot.
///
/// <para>
/// <b>The rule these handlers follow.</b> A fact that states a transition sets the value; the checkpoint is
/// never used as a catch-all, and nothing is written here that no fact states (the one exception is a
/// legacy document whose traits no creation fact carried — it is marked <c>TraitsMigrated = false</c> and
/// the restore derives them deterministically, exactly as it did before this phase).
/// </para>
/// </summary>
public partial class GenosProjection
{
    // ---- identity: traits and appearance ---------------------------------------------------------

    /// <summary>
    /// A newborn's document is created by its birth fact — no <c>GenosCreated</c> is emitted at birth — and
    /// the birth fact states the linkage and the traits the child was generated with.
    /// </summary>
    public GenosDocument Create(BirthRecorded e)
    {
        var document = new GenosDocument
        {
            Id = DocumentIds.ForNetworkId(e.ChildNetworkId),
            NetworkId = (long)e.ChildNetworkId,
            Name = e.Name,
            Age = 0,
            Stage = LifecycleClassifier.Classify(0).ToString(),
            // A genos born (or created) after the last checkpoint has no checkpoint rows yet. Its volatile
            // state is the state creation gave it — full needs and no action — so the document states that
            // rather than leaving zeros that would read as a starving genos.
            Hunger = 100f,
            Energy = 100f,
            Hygiene = 100f,
            Bladder = 100f,
            CurrentAction = "Idle",
            BirthPregnancyNetworkId = (long)e.PregnancyNetworkId,
            BirthTick = e.Tick,
            LastAgedTick = e.Tick,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        ApplyTraits(document, e.Traits);
        return document;
    }

    public async Task Project(GenosDied e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.IsDead = true;
            doc.DeathTick = e.Tick;
            doc.DeathCause = e.Cause;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(MaxAgeReached e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.MaxAgeFlagged = true;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    // ---- birth linkage ----------------------------------------------------------------------------

    // ---- health ------------------------------------------------------------------------------------

    public async Task Project(HealthRestored e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.Health = e.Health;
            doc.HealthLastCareTick = e.Tick;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(MedicalCarePurchased e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.HealthLastCareTick = e.Tick;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    // ---- schooling: skills and enrolment ------------------------------------------------------------

    /// <summary>
    /// The whole schooling record, one fact per student per school month. The profile is stored as state
    /// rather than as a delta because the education system computes it from aptitude, school quality and
    /// attendance: a replay of deltas would have to reproduce all three to land on the same numbers.
    /// </summary>
    public async Task Project(SchoolingRecorded e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.SkillProgramming = e.Programming;
            doc.SkillArt = e.Art;
            doc.SkillCooking = e.Cooking;
            doc.SkillMedical = e.Medical;
            doc.SkillEngineering = e.Engineering;
            doc.SkillSales = e.Sales;
            doc.EnrollmentMonths = e.MonthsAttended;
            doc.EnrollmentAttendance = e.Attendance;
            doc.IsUnenrolled = e.IsUnenrolled;
            doc.EnrollmentSchoolNetworkId = (long)e.SchoolNetworkId;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(StudentEnrolled e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.EnrollmentSchoolNetworkId = (long)e.SchoolNetworkId;
            doc.IsUnenrolled = false;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(StudentUnenrolled e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.EnrollmentSchoolNetworkId = 0;
            doc.IsUnenrolled = true;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    // ---- money: wallet and savings ----------------------------------------------------------------

    /// <summary>
    /// <b>The wallet is a fold of transfers</b> (P1c). Every money movement the simulation makes is written
    /// to <c>FinanceLedger</c>, whose sink now emits <see cref="LedgerEntryRecorded"/> — so a genos's cash is
    /// the sum of the transfers it is a party to, not a checkpointed balance.
    ///
    /// <para>
    /// <b>No known gap.</b> Three paths used to credit a household head's wallet with a ledger leg that
    /// named the <i>household</i> rather than the head — <c>RentSystem</c>'s landlord credit,
    /// <c>HousingMoveSystem</c>'s deposit credit and <c>HousingRepository</c>'s sale proceeds — so a landlord
    /// genos's income was invisible to this fold. They now name the head
    /// (<c>HouseholdFinanceService.PayeeNetworkId</c>), which is the wallet the credit lands in: one leg,
    /// both sides real, no balance moved.
    ///
    /// <b>Savings are excluded here</b>: a deposit moves money between the same genos's two pots, and
    /// <c>LedgerEntryRecorded</c> records both sides with the genos's id, so it cannot say which pot. The
    /// savings facts (<see cref="SavingsDeposited"/>, <see cref="SavingsWithdrawn"/>,
    /// <see cref="SavingsInterestPaid"/>) state that transition exactly and are folded below; counting them
    /// here as well would double the balance.
    /// </para>
    /// </summary>
    public async Task Project(LedgerEntryRecorded e, IDocumentOperations ops)
    {
        if (e.AmountCents <= 0)
            return;

        if (e.Kind is nameof(LedgerKind.SavingsDeposit)
            or nameof(LedgerKind.SavingsWithdrawal)
            or nameof(LedgerKind.SavingsInterest))
        {
            return;
        }

        if (e.FromNetworkId is { } from)
        {
            await UpdateByNetworkId(ops, from, doc =>
            {
                doc.WalletCents -= e.AmountCents;
                doc.HasWallet = true;
                doc.UpdatedAt = DateTimeOffset.UtcNow;
            });
        }

        if (e.ToNetworkId is { } to && to != e.FromNetworkId)
        {
            await UpdateByNetworkId(ops, to, doc =>
            {
                doc.WalletCents += e.AmountCents;
                doc.HasWallet = true;
                doc.UpdatedAt = DateTimeOffset.UtcNow;
            });
        }
    }

    public async Task Project(SavingsDeposited e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosId, doc =>
        {
            doc.SavingsCents += e.AmountCents;
            doc.WalletCents -= e.AmountCents;
            doc.HasWallet = true;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(SavingsWithdrawn e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosId, doc =>
        {
            doc.SavingsCents -= e.AmountCents;
            doc.WalletCents += e.AmountCents;
            doc.HasWallet = true;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(SavingsInterestPaid e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosId, doc =>
        {
            doc.SavingsCents += e.AmountCents;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    /// <summary>
    /// Estate settlement empties the deceased's two pots: <c>EstateSettlementSystem</c> sets both balances to
    /// zero when it starts and then pays the funeral, the debts, the heirs and the escheat out of them. Those
    /// payouts are ledger legs naming the deceased, so the fold would otherwise leave a dead genos with a
    /// negative wallet and an untouched savings account. The emptied pot is a <b>state</b> the settlement
    /// fact states, and folding it here is what keeps a restored dead genos at the same zero the live world
    /// leaves it at. (The estate family itself — queue, heirs, distribution — is P1n's.)
    /// </summary>
    public async Task Project(EstateSettled e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.WalletCents = 0;
            doc.SavingsCents = 0;
            doc.HasWallet = true;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    // ---- consumption and pension --------------------------------------------------------------------

    public async Task Project(ConsumptionRecorded e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.UnmetDemandCents = e.UnmetDemandCents;
            doc.LastCycleSpentCents = e.LastCycleSpentCents;
            doc.ConsumptionLifetimeCents = e.LifetimeSpentCents;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(PensionAccrued e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.PensionEmployeeCents += e.EmployeeCents;
            doc.PensionEmployerCents += e.EmployerCents;
            doc.PensionCycles = Math.Max(doc.PensionCycles, e.Cycles);
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    // ---- employment ----------------------------------------------------------------------------------

    public async Task Project(EmployeeHired e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosId, doc =>
        {
            doc.EmployerNetworkId = (long)e.CompanyId;
            doc.OfficeNetworkId = (long)e.OfficeNetworkId;
            doc.Position = e.Position;
            doc.SalaryCents = e.SalaryCents;
            doc.Seniority = e.Seniority;
            doc.HiredAtTick = e.Tick;
            doc.IsLookingForWork = false;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(EmployeeFired e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosId, doc =>
        {
            doc.EmployerNetworkId = 0;
            doc.OfficeNetworkId = 0;
            doc.SalaryCents = 0;
            doc.Position = string.Empty;
            doc.IsAtWork = false;
            doc.ShiftTicksRemaining = 0;
            if (e.UnpaidSeveranceCents > 0)
            {
                doc.ClaimCompanyNetworkId = (long)e.CompanyId;
                doc.SeveranceCents += e.UnpaidSeveranceCents;
                if (doc.ClaimFirstTick == 0)
                    doc.ClaimFirstTick = e.Tick;
            }

            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(EmployeeResigned e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosId, doc =>
        {
            doc.EmployerNetworkId = 0;
            doc.OfficeNetworkId = 0;
            doc.SalaryCents = 0;
            doc.Position = string.Empty;
            doc.IsAtWork = false;
            doc.ShiftTicksRemaining = 0;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(EmployeeRetired e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.EmployerNetworkId = 0;
            doc.OfficeNetworkId = 0;
            doc.SalaryCents = 0;
            doc.IsAtWork = false;
            doc.ShiftTicksRemaining = 0;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(SalaryAdjusted e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.SalaryCents = e.SalaryCents;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(AttendanceRecorded e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.EmploymentAttendance = e.Attendance;
            doc.EmploymentShiftsCompleted = e.ShiftsCompleted;
            doc.EmploymentShiftsExpected = e.ShiftsExpected;
            doc.EmploymentTenureCycles = e.TenureCycles;
            doc.EmploymentConsecutiveLowMonths = e.ConsecutiveLowMonths;
            doc.EmploymentHighPerformanceMonths = e.HighPerformanceMonths;
            doc.EmploymentInterruptions = e.Interruptions;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(PerformanceReview e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.EmploymentPerformance = e.Performance;
            doc.EmploymentWarnings = e.Warnings;
            doc.EmploymentLastReviewTick = e.Tick;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(EmployeeWarned e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.EmploymentWarnings = e.Warnings;
            doc.EmploymentPerformance = e.Performance;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    // ---- the claim an ended employment leaves -------------------------------------------------

    /// <summary>
    /// Payroll could not fund a cycle's wage. The claim accumulates the unpaid amounts — the same arithmetic
    /// <c>PayrollSystem.RecordClaim</c> does on the live component — and the first deferral dates it.
    /// </summary>
    public async Task Project(WagesDeferred e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosId, doc =>
        {
            doc.ClaimCompanyNetworkId = (long)e.CompanyId;
            doc.UnpaidGrossCents += e.UnpaidGrossCents;
            doc.UnpaidNetCents += e.UnpaidNetCents;
            doc.ClaimCycles++;
            if (doc.ClaimFirstTick == 0)
                doc.ClaimFirstTick = e.Tick;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    /// <summary>
    /// Arrears were paid out. <c>PayrollSystem</c> releases the net first and then reduces the gross by the
    /// same amount, so the fold does it in that order — the same arithmetic, from the same number.
    /// </summary>
    public async Task Project(WageArrearsSettled e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosId, doc =>
        {
            doc.UnpaidNetCents = Math.Max(0, doc.UnpaidNetCents - e.AmountCents);
            doc.UnpaidGrossCents = doc.UnpaidNetCents == 0
                ? 0
                : Math.Max(0, doc.UnpaidGrossCents - e.AmountCents);
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    // ---- retirement and unemployment ----------------------------------------------------------

    public async Task Project(Retired e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.RetirementMonthlyCents = e.MonthlyPensionCents;
            doc.RetirementStartedTick = e.Tick;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(PensionReduced e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.RetirementReduced = e.PaidCents < e.DueCents;
            doc.RetirementMeansTested = true;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(UnemploymentStarted e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.UnemploymentStartedTick = e.Tick;
            doc.UnemploymentBenefitCents = e.BenefitCents;
            doc.UnemploymentMaxCycles = e.MaxCycles;
            doc.UnemploymentEligible = e.Eligible;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(BenefitPaid e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.UnemploymentCyclesClaimed = Math.Max(doc.UnemploymentCyclesClaimed, e.Cycle);
            doc.UnemploymentMaxCycles = Math.Max(doc.UnemploymentMaxCycles, e.MaxCycles);
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(BenefitExhausted e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.UnemploymentUnpaidCycles++;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    public async Task Project(UnemploymentEnded e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.UnemploymentMaxCycles = 0;
            doc.UnemploymentBenefitCents = 0;
            doc.UnemploymentEligible = false;
            doc.UnemploymentStartedTick = 0;
            doc.UnemploymentCyclesClaimed = 0;
            doc.UnemploymentUnpaidCycles = 0;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    // ---- the job search -------------------------------------------------------------------------

    public async Task Project(JobSearchStateChanged e, IDocumentOperations ops)
    {
        await UpdateByNetworkId(ops, e.GenosNetworkId, doc =>
        {
            doc.IsLookingForWork = e.IsLookingForWork;
            if (e.DesiredSalaryCents > 0)
                doc.DesiredSalaryCents = e.DesiredSalaryCents;
            doc.UpdatedAt = DateTimeOffset.UtcNow;
        });
    }

    // ---- the trait payload itself --------------------------------------------------------------

    /// <summary>
    /// Writes the trait payload a creation fact carries onto the document. A creation fact from before P1c
    /// carries none, and the document keeps <c>TraitsMigrated = false</c> — which is a statement, not a
    /// default: the loader passes it through, and the restore derives the traits deterministically from the
    /// world seed and the network id exactly as its migration path already did.
    /// </summary>
    private static void ApplyTraits(GenosDocument document, GenosTraits? traits)
    {
        if (traits is null)
            return;

        document.TraitsMigrated = true;
        document.AppearanceMigrated = true;
        document.Sex = traits.Sex;
        document.Temperament = traits.Temperament;
        document.Aptitude = traits.Aptitude;
        document.Morphotype = traits.Morphotype;
        document.Handedness = traits.Handedness;
        document.HeightPotential = traits.HeightPotential;
        document.EyeColorTrait = traits.EyeColor;
        document.HairColorTrait = traits.HairColor;
        document.SkinToneTrait = traits.SkinTone;
        document.FaceShapeTrait = traits.FaceShape;
        document.AppearanceVersion = (byte)Math.Clamp(traits.AppearanceVersion, 1, byte.MaxValue);
    }
}
