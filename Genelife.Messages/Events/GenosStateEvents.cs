namespace Genelife.Messages.Events;

/// <summary>
/// The heritable trait set a genos is created with, as a payload shared by the two facts that can state
/// it: <see cref="GenosCreated"/> (seed, immigration, admin creation) and <see cref="BirthRecorded"/>
/// (a newborn). Values are the persisted integers of the enums in
/// <c>Genelife.Components.Gen.Traits</c> — append-only, never renumbered.
///
/// <para>
/// P1c, <c>docs/plans/event-sourced-world-state.md</c> §5. Until this payload existed, a genos's traits
/// lived only in the world snapshot: <c>WorldSnapshotCapture</c> read them off the ECS entity and the
/// blob carried them, so the loader could not build the entity without the blob.
/// </para>
/// </summary>
public sealed record GenosTraits(
    int Sex,
    int Temperament,
    int Aptitude,
    int Morphotype,
    int Handedness,
    int HeightPotential,
    int EyeColor,
    int HairColor,
    int SkinTone,
    int FaceShape,
    int AppearanceVersion);

/// <summary>
/// The genos's schooling record, emitted by the education system when it advances a student's skills
/// (P1c). One fact per student per school month, carrying the whole profile rather than one skill.
///
/// <para>
/// <b>Why a new fact, and why not the existing <c>SkillMilestoneReached</c>.</b> That event states only
/// the crossings (0.25 / 0.5 / 0.75) it announces, so a fold of milestones loses every value that did
/// not cross a threshold — the profile would come back wrong. The profile and the month counters are
/// advanced by one loop in <c>EducationSystem</c> and by nothing else, so stating them there is the
/// minimal fact that names the transition.
/// </para>
/// </summary>
public sealed record SchoolingRecorded(
    ulong GenosNetworkId,
    float Programming,
    float Art,
    float Cooking,
    float Medical,
    float Engineering,
    float Sales,
    int MonthsAttended,
    float Attendance,
    bool IsUnenrolled,
    ulong SchoolNetworkId,
    long Tick);

/// <summary>
/// The genos's consumption standing at the end of a spending cycle (P1c): what it could not buy, what it
/// spent in the cycle, and what it has spent in its life.
///
/// <para>
/// <b>Why a new fact.</b> <c>PurchaseBooked</c> is declared but never emitted, and
/// <c>ConsumerSpendingBatchCompleted</c> / <c>UnmetDemandRecorded</c> are household and world aggregates:
/// neither states which genos fell short by how much. <c>ConsumptionState</c> is rebuilt from this fact,
/// written once per genos per cycle by the system that already computes the three values.
/// </para>
/// </summary>
public sealed record ConsumptionRecorded(
    ulong GenosNetworkId,
    long UnmetDemandCents,
    long LastCycleSpentCents,
    long LifetimeSpentCents,
    long Tick);

/// <summary>
/// The genos's job-search standing (P1c): whether it is looking for work and the salary it wants.
///
/// <para>
/// <b>Why a new fact.</b> <c>JobSeeker</c> is added and removed by nine different systems and no event
/// states the transition — <c>EmployeeHired</c> says a hire happened, not that the search ended, and
/// nothing says it started. The loader needs <c>JobSeeker</c> for the ECS entity, and the desired salary
/// is a value no existing fact carries for the paths that set it.
/// </para>
/// </summary>
public sealed record JobSearchStateChanged(
    ulong GenosNetworkId,
    bool IsLookingForWork,
    long DesiredSalaryCents,
    string Reason,
    long Tick);
