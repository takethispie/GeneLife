using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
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
/// The finished product of one periodic world save: the world snapshot that goes to
/// the append-only store and the document batch that goes to Marten. Both were built
/// incrementally by the tick thread and are handed to a background writer.
/// </summary>
public sealed record WorldSaveSnapshot(
    PersistedWorldState State,
    IWorldSaveBatch? Batch,
    int Slices,
    double CaptureMilliseconds,
    double WorstSliceMilliseconds);

/// <summary>
/// The periodic world-save state machine: requests, the bounded slice-per-tick capture and
/// the result hand-off. It owns the capture state and never takes the world lock — the
/// engine drives <see cref="BeginSlice"/>, steps the capture inside its own write-lock
/// scope and reports the outcome back through <see cref="CompleteSlice"/>.
/// </summary>
internal sealed class WorldSnapshotCapture
{
    /// <summary>
    /// Entities materialised per tick while a periodic save is capturing. Small enough
    /// that one slice stays far inside the tick budget, large enough that an 11k-entity
    /// world is captured in a couple of seconds.
    /// </summary>
    public const int DefaultSnapshotSliceEntities = SimulationEngine.DefaultSnapshotSliceEntities;

    private readonly SimulationEngine engine;

    public WorldSnapshotCapture(SimulationEngine engine) => this.engine = engine;

    private static ulong GetNetworkId(World world, Entity entity) => SimulationEngine.GetNetworkId(world, entity);

    private readonly object snapshotCaptureGate = new();
    private IncrementalSnapshot? activeSnapshotCapture;
    private TaskCompletionSource<WorldSaveSnapshot?>? pendingSnapshotResult;
    private bool snapshotRequested;
    private int snapshotSliceEntities = DefaultSnapshotSliceEntities;
    private NetworkIdRegistry? snapshotNetworkIds;
    private long skippedSnapshots;
    private int snapshotCaptureActive;

    /// <summary>Entities materialised per tick by the periodic save.</summary>
    public int SnapshotSliceEntities
    {
        get => Volatile.Read(ref snapshotSliceEntities);
        set => Volatile.Write(ref snapshotSliceEntities, Math.Max(1, value));
    }

    /// <summary>
    /// Saves the periodic timer asked for but could not start because the previous one
    /// was still capturing or writing. Recorded rather than queued: a save that cannot
    /// keep up is visible, not silently piled up behind the tick.
    /// </summary>
    public long SkippedSnapshots => Interlocked.Read(ref skippedSnapshots);

    /// <summary>
    /// Asks the tick thread to capture a snapshot. Returns a task that completes with the
    /// finished snapshot, or <c>null</c> when a capture is already pending or running — the
    /// caller must not queue: a save that is behind is skipped and recorded.
    /// </summary>
    public Task<WorldSaveSnapshot?>? TryRequestWorldSave(NetworkIdRegistry networkIds)
    {
        lock (snapshotCaptureGate)
        {
            if (snapshotRequested || activeSnapshotCapture is not null)
            {
                Interlocked.Increment(ref skippedSnapshots);
                return null;
            }

            snapshotRequested = true;
            snapshotNetworkIds = networkIds;
            pendingSnapshotResult = new TaskCompletionSource<WorldSaveSnapshot?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref snapshotCaptureActive, 1);
            return pendingSnapshotResult.Task;
        }
    }

    /// <summary>
    /// Drops a pending or in-flight capture (simulation stopping). The waiting caller
    /// receives <c>null</c> and does not write anything.
    /// </summary>
    public void AbandonSnapshot()
    {
        TaskCompletionSource<WorldSaveSnapshot?>? result;
        lock (snapshotCaptureGate)
        {
            snapshotRequested = false;
            activeSnapshotCapture = null;
            snapshotNetworkIds = null;
            result = pendingSnapshotResult;
            pendingSnapshotResult = null;
            Volatile.Write(ref snapshotCaptureActive, 0);
        }

        result?.TrySetResult(null);
    }

    /// <summary>True when a capture is requested or already in flight. Lock-free hot path.</summary>
    public bool HasWork => Volatile.Read(ref snapshotCaptureActive) != 0;

    /// <summary>
    /// Starts the capture the tick asked for, if the request is still pending. The engine
    /// calls this from its tick and steps the returned capture inside its write lock.
    /// </summary>
    public IncrementalSnapshot? BeginSlice(
        World world,
        IWorldPersistence? worldPersistence,
        Genelife.Components.Employment.EmploymentIndex? employmentIndex)
    {
        lock (snapshotCaptureGate)
        {
            if (snapshotRequested && activeSnapshotCapture is null)
            {
                snapshotRequested = false;
                activeSnapshotCapture = new IncrementalSnapshot(
                    engine,
                    world,
                    snapshotNetworkIds!,
                    snapshotSliceEntities,
                    worldPersistence,
                    employmentIndex);
            }

            return activeSnapshotCapture;
        }
    }

    /// <summary>Publishes the finished capture — or waits for the next slice.</summary>
    public void CompleteSlice(IncrementalSnapshot capture, bool finished)
    {
        if (!finished)
            return;

        TaskCompletionSource<WorldSaveSnapshot?>? result;
        lock (snapshotCaptureGate)
        {
            if (!ReferenceEquals(activeSnapshotCapture, capture))
                return;

            activeSnapshotCapture = null;
            snapshotNetworkIds = null;
            result = pendingSnapshotResult;
            pendingSnapshotResult = null;
            Volatile.Write(ref snapshotCaptureActive, 0);
        }

        result?.TrySetResult(capture.ToResult());
    }

    /// <summary>Drops the in-flight capture after a failed slice, faulting the waiting save.</summary>
    public void Fail(Exception ex)
    {
        TaskCompletionSource<WorldSaveSnapshot?>? result;
        lock (snapshotCaptureGate)
        {
            activeSnapshotCapture = null;
            snapshotRequested = false;
            snapshotNetworkIds = null;
            result = pendingSnapshotResult;
            pendingSnapshotResult = null;
            Volatile.Write(ref snapshotCaptureActive, 0);
        }

        result?.TrySetException(ex);
    }

    /// <summary>
    /// One world save, materialised a slice at a time by the tick thread.
    ///
    /// The entity list is copied once under the world lock at the start; each tick then
    /// materialises <c>sliceSize</c> entities and their persisted documents. The tick is
    /// pinned at the start (<see cref="pinnedTick"/>) so the snapshot is labelled with the
    /// tick it began at, but it spans several ticks: that is acceptable for a periodic
    /// save, and it is the trade that keeps the world lock free for the tick loop. No lock
    /// is ever held across a slice boundary.
    /// </summary>
    internal sealed class IncrementalSnapshot
    {
        private readonly SimulationEngine owner;
        private readonly World world;
        private readonly NetworkIdRegistry networkIds;
        private readonly int sliceSize;
        private readonly IWorldSaveBatchBuilder? batchBuilder;
        private readonly long pinnedTick;

        private List<Entity>? entities;
        private int offset;
        private int slices;
        private double sliceTotalMilliseconds;
        private double worstSlice;

        private readonly List<PersistedGenos> genoses = new();
        private readonly List<(Entity Entity, PersistedGenos Document)> genosDocuments = new();
        private readonly List<PersistedSchool> schools = new();
        private readonly List<PersistedCompany> companies = new();
        private readonly List<PersistedOffice> offices = new();
        private readonly List<(Entity Entity, JobPosting Posting, NetworkId NetworkId)> postingCandidates = new();
        private readonly List<PersistedPosting> postings = new();
        private readonly List<PersistedApplication> applications = new();
        private readonly Dictionary<Entity, int> openSeatsByPosting = new();
        private readonly List<PersistedProperty> properties = new();
        private readonly List<PersistedHousingUnit> housingUnits = new();
        private readonly List<PersistedHousehold> households = new();
        private readonly List<PersistedHouseholdMember> householdMembers = new();
        private readonly List<PersistedRelationship> relationships = new();
        private readonly List<PersistedPregnancy> pregnancies = new();
        private readonly List<PersistedTrust> trusts = new();
        private readonly List<PersistedStateCare> stateCare = new();
        private readonly List<PersistedConstructionProject> constructionProjects = new();
        private readonly List<PersistedFamilyInvitation> familyInvitations = new();
        private readonly List<PersistedUtilityNetwork> utilityNetworks = new();
        private readonly List<PersistedServiceLink> serviceLinks = new();
        private readonly List<PersistedHouseholdMeter> householdMeters = new();
        private readonly List<PersistedStoreInventory> storeInventories = new();
        private readonly List<PersistedNutrition> nutrition = new();

        private bool complete;

        public IncrementalSnapshot(
            SimulationEngine owner,
            World world,
            NetworkIdRegistry networkIds,
            int sliceSize,
            IWorldPersistence? worldPersistence,
            Genelife.Components.Employment.EmploymentIndex? employmentIndex)
        {
            this.owner = owner;
            this.world = world;
            this.networkIds = networkIds;
            this.sliceSize = Math.Max(1, sliceSize);
            this.pinnedTick = owner.TickUnlocked;
            batchBuilder = worldPersistence is not null && employmentIndex is not null
                ? worldPersistence.BeginBuild(world, employmentIndex)
                : null;
        }

        public int Slices => slices;

        public double CaptureMilliseconds => sliceTotalMilliseconds;

        public double WorstSliceMilliseconds => worstSlice;

        public void RecordSliceMilliseconds(double milliseconds)
        {
            slices++;
            sliceTotalMilliseconds += milliseconds;
            if (milliseconds > worstSlice)
                worstSlice = milliseconds;
        }

        /// <summary>
        /// Materialises the next slice. The caller holds the world write lock. Returns
        /// true once the last slice has landed and the state is complete.
        /// </summary>
        public bool Step()
        {
            if (complete)
                return true;

            if (entities is null)
            {
                entities = new List<Entity>(world.Size);
                var allEntities = new QueryDescription();
                world.Query(in allEntities, (Entity entity) => entities.Add(entity));
            }

            var list = entities!;
            var span = CollectionsMarshal.AsSpan(list);
            var end = (int)Math.Min(list.Count, (long)offset + sliceSize);
            var slice = span[offset..end];

            foreach (var entity in slice)
                CaptureEntity(entity);

            batchBuilder?.AddEntities(slice);

            offset = end;
            if (offset < entities.Count)
                return false;

            Complete();
            complete = true;
            return true;
        }

        public WorldSaveSnapshot ToResult() =>
            new(State!, Batch, slices, sliceTotalMilliseconds, worstSlice);

        private PersistedWorldState? State { get; set; }

        private IWorldSaveBatch? Batch { get; set; }

        private void CaptureEntity(Entity entity)
        {
            if (!world.IsAlive(entity))
                return;

            CaptureGenos(entity);

            if (world.Has<OpenPosition>(entity))
            {
                var seat = world.Get<OpenPosition>(entity);
                openSeatsByPosting[seat.Posting] = openSeatsByPosting.GetValueOrDefault(seat.Posting) + 1;
            }

            if (world.Has<JobPosting>(entity) && world.Has<NetworkId>(entity))
                postingCandidates.Add((entity, world.Get<JobPosting>(entity), world.Get<NetworkId>(entity)));

            if (world.Has<JobApplication>(entity))
            {
                var app = world.Get<JobApplication>(entity);
                applications.Add(new PersistedApplication
                {
                    Id = app.Id,
                    ApplicantNetworkId = GetNetworkId(world, app.Applicant),
                    PostingNetworkId = GetNetworkId(world, app.JobPosting),
                    CompanyNetworkId = GetNetworkId(world, app.Company),
                    Position = app.Position,
                    Status = app.Status.ToString(),
                    MatchScore = app.MatchScore,
                    ApplicationDate = app.ApplicationDate,
                    CreatedTick = app.CreatedTick
                });
            }

            if (world.Has<School>(entity) && world.Has<NetworkId>(entity))
            {
                var school = world.Get<School>(entity);
                var nid = world.Get<NetworkId>(entity);
                schools.Add(new PersistedSchool
                {
                    NetworkId = nid.Value,
                    Name = school.Name,
                    District = school.District,
                    Capacity = school.Capacity,
                    Quality = school.Quality,
                    Emphasis = (int)school.Emphasis,
                    MonthlyCostCents = school.MonthlyCost.Cents,
                    OwnerNetworkId = GetNetworkId(world, school.Owner),
                    Enrolled = school.Enrolled
                });
            }

            if (world.Has<CompanyName>(entity) && world.Has<NetworkId>(entity))
            {
                var cname = world.Get<CompanyName>(entity);
                var nid = world.Get<NetworkId>(entity);
                var company = new PersistedCompany
                {
                    Name = cname.Name,
                    NetworkId = nid.Value
                };

                if (world.Has<CompanyAccount>(entity))
                {
                    ref var account = ref world.Get<CompanyAccount>(entity);
                    company.HasAccount = true;
                    company.BalanceCents = account.Balance.Cents;
                    company.ReservedCents = account.ReservedForPayroll.Cents;
                    company.RevenueLastCycleCents = account.RevenueLastCycle.Cents;
                    company.WagesLastCycleCents = account.WagesLastCycle.Cents;
                    company.CostsLastCycleCents = account.CostsLastCycle.Cents;
                    company.InterestPaidLastCycleCents = account.InterestPaidLastCycle.Cents;
                    company.RevenueThisCycleCents = account.RevenueThisCycle.Cents;
                    company.WagesThisCycleCents = account.WagesThisCycle.Cents;
                    company.CostsThisCycleCents = account.CostsThisCycle.Cents;
                    company.InterestPaidThisCycleCents = account.InterestPaidThisCycle.Cents;
                    company.ArrearsCents = account.Arrears.Cents;
                    company.TaxArrearsCents = account.TaxArrears.Cents;
                    company.LossCarryForwardCents = account.LossCarryForward.Cents;
                    company.LossCarryForwardExpiresAtTick = account.LossCarryForwardExpiresAtTick;
                    company.LastProfitCents = account.LastProfit.Cents;
                    company.LastTaxPaidCents = account.LastTaxPaid.Cents;
                    company.Solvency = account.State.ToString();
                    company.StateChangedTick = account.StateChangedAtTick;
                    company.ArrearsCycles = account.ArrearsCycles;
                    company.InsolventCycles = account.InsolventCycles;
                    company.HiringFrozen = account.HiringFrozen;
                }

                companies.Add(company);
            }

            if (world.Has<Office>(entity) && world.Has<NetworkId>(entity))
            {
                var office = world.Get<Office>(entity);
                var nid = world.Get<NetworkId>(entity);
                offices.Add(new PersistedOffice
                {
                    NetworkId = nid.Value,
                    CompanyNetworkId = GetNetworkId(world, office.Company),
                    Name = office.OfficeName,
                    Capacity = office.Capacity,
                    OperatingCostCents = office.OperatingCostPerCycle.Cents,
                    SeatsUsed = office.SeatsUsed,
                    IsClosed = office.IsClosed
                });
            }

            if (world.Has<Property>(entity) && world.Has<NetworkId>(entity))
            {
                var property = world.Get<Property>(entity);
                var nid = world.Get<NetworkId>(entity);
                properties.Add(new PersistedProperty
                {
                    NetworkId = nid.Value,
                    OwnerNetworkId = GetNetworkId(world, property.Owner),
                    Name = property.Name,
                    District = property.District,
                    UnitCount = property.UnitCount,
                    Condition = property.Condition,
                    Neighbourhood = property.NeighbourhoodScore,
                    MonthlyUpkeepCents = property.MonthlyUpkeep.Cents,
                    IsShelter = property.IsShelter
                });
            }

            if (world.Has<HousingUnit>(entity) && world.Has<NetworkId>(entity))
            {
                var unit = world.Get<HousingUnit>(entity);
                var nid = world.Get<NetworkId>(entity);
                housingUnits.Add(new PersistedHousingUnit
                {
                    NetworkId = nid.Value,
                    PropertyNetworkId = GetNetworkId(world, unit.Property),
                    UnitNumber = unit.UnitNumber,
                    Tier = unit.Tier.ToString(),
                    Capacity = unit.Capacity,
                    BaseRentCents = unit.BaseRent.Cents,
                    Condition = unit.Condition,
                    IsVacant = unit.IsVacant,
                    OwnerNetworkId = GetNetworkId(world, unit.Owner),
                    PurchasePriceCents = unit.PurchasePrice.Cents,
                    OccupantCount = unit.OccupantCount,
                    IsCondemned = unit.IsCondemned,
                    // P1e: still written (P2 removes the collection), and now stated by the unit's document
                    // too — the marker is a column there, folded from units_held_for_arrival.
                    IsHeldForArrival = world.Has<Genelife.Components.Housing.HeldForArrival>(entity)
                });
            }

            if (world.Has<Household>(entity) && world.Has<NetworkId>(entity))
            {
                var household = world.Get<Household>(entity);
                var nid = world.Get<NetworkId>(entity);
                households.Add(new PersistedHousehold
                {
                    NetworkId = nid.Value,
                    HeadNetworkId = GetNetworkId(world, household.Head),
                    UnitNetworkId = GetNetworkId(world, household.Unit),
                    Tenure = household.Tenure.ToString(),
                    MonthlyRentCents = household.MonthlyRent.Cents,
                    MoveInTick = household.MoveInTick,
                    ArrearsCycles = household.ArrearsCycles,
                    RentArrearsCents = household.RentArrears.Cents,
                    UtilityArrearsCents = household.UtilityArrears.Cents,
                    DebtCents = household.Debt.Cents,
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
            }

            if (world.Has<HouseholdMember>(entity))
            {
                var member = world.Get<HouseholdMember>(entity);
                householdMembers.Add(new PersistedHouseholdMember
                {
                    HouseholdNetworkId = GetNetworkId(world, member.Household),
                    GenosNetworkId = GetNetworkId(world, entity),
                    Role = member.Role.ToString()
                });
            }

            if (world.Has<Relationship>(entity))
            {
                // P1f: still written (P2 removes the collection), and no longer read at load — a live edge loads
                // from its RelationshipDocument, folded from relationship_formed / relationship_ended. The
                // ended-tick below is the shape the restore used to read — and the reason the document does not need
                // one: here a live ExPartner edge is given a non-null ended tick, while the fold writes that tick only
                // in relationship_ended, so in the document it is null exactly when the edge is live.
                var relationship = world.Get<Relationship>(entity);
                var networkId = GetNetworkId(world, entity);
                var fromId = GetNetworkId(world, relationship.From);
                var toId = GetNetworkId(world, relationship.To);
                if (networkId != 0 && fromId != 0 && toId != 0)
                {
                    relationships.Add(new PersistedRelationship
                    {
                        NetworkId = networkId,
                        FromGenosNetworkId = fromId,
                        ToGenosNetworkId = toId,
                        Kind = relationship.Kind.ToString(),
                        Source = relationship.Source.ToString(),
                        SinceTick = relationship.SinceTick,
                        EndedTick = relationship.Kind == RelationshipKind.ExPartner
                            ? relationship.SinceTick
                            : null
                    });
                }
            }

            if (world.Has<Pregnancy>(entity) && world.Has<NetworkId>(entity))
            {
                var pregnancy = world.Get<Pregnancy>(entity);
                var nid = world.Get<NetworkId>(entity);
                var carryingId = GetNetworkId(world, pregnancy.CarryingParent);
                var otherId = GetNetworkId(world, pregnancy.OtherParent);
                if (carryingId != 0 && otherId != 0)
                {
                    pregnancies.Add(new PersistedPregnancy
                    {
                        NetworkId = nid.Value,
                        CarryingParentNetworkId = carryingId,
                        OtherParentNetworkId = otherId,
                        ConceivedTick = pregnancy.ConceivedTick,
                        DueTick = pregnancy.DueTick,
                        RiskBasisPoints = pregnancy.RiskBasisPoints,
                        HealthAtConception = pregnancy.HealthAtConception,
                        Status = pregnancy.Status.ToString(),
                        Source = pregnancy.Source.ToString(),
                        LastProgressTick = pregnancy.LastProgressTick,
                        ChildrenExpected = pregnancy.ChildrenExpected,
                        Complications = pregnancy.Complications,
                        CarePaidCents = pregnancy.CarePaid.Cents,
                        CareArrearsCents = pregnancy.CareArrears.Cents,
                        CareMonths = pregnancy.CareMonths,
                        MissedCareMonths = pregnancy.MissedCareMonths,
                        ResolvedTick = pregnancy.ResolvedTick
                    });
                }
            }

            if (world.Has<TrustAccount>(entity) && world.Has<NetworkId>(entity))
            {
                var trust = world.Get<TrustAccount>(entity);
                var networkId = world.Get<NetworkId>(entity);
                var beneficiaryId = GetNetworkId(world, trust.Beneficiary);
                // A trust outlives its beneficiary when the beneficiary dies (the entity is
                // destroyed, so the id resolves to 0). Restore refuses such a row -- "Trust N
                // references a missing beneficiary 0" -- and that threw away the WHOLE world
                // on the next boot. An orphaned trust is unreachable state: it is not saved,
                // so the document it lives in still restores.
                if (beneficiaryId != 0)
                {
                    trusts.Add(new PersistedTrust
                    {
                        NetworkId = networkId.Value,
                        BeneficiaryNetworkId = beneficiaryId,
                        GuardianNetworkId = GetNetworkId(world, trust.Guardian),
                        BalanceCents = trust.Balance.Cents,
                        CreatedTick = trust.CreatedTick,
                        ReleaseAgeTicks = trust.ReleaseAgeTicks,
                        SourceGenosNetworkId = trust.SourceGenosNetworkId
                    });
                }
            }

            if (world.Has<StateCare>(entity) && world.Has<NetworkId>(entity))
            {
                var care = world.Get<StateCare>(entity);
                var networkId = world.Get<NetworkId>(entity);
                stateCare.Add(new PersistedStateCare
                {
                    ChildNetworkId = networkId.Value,
                    SinceTick = care.SinceTick,
                    MonthlyCostCents = care.MonthlyCost.Cents
                });
            }

            if (world.Has<ConstructionProject>(entity) && world.Has<NetworkId>(entity))
            {
                var project = world.Get<ConstructionProject>(entity);
                var nid = world.Get<NetworkId>(entity);
                constructionProjects.Add(new PersistedConstructionProject
                {
                    ProjectId = project.ProjectId == 0 ? nid.Value : project.ProjectId,
                    DeveloperNetworkId = GetNetworkId(world, project.Developer),
                    District = project.District,
                    Tier = project.Tier.ToString(),
                    Units = project.Units,
                    CostCents = project.Cost.Cents,
                    PaidToDateCents = project.PaidToDate.Cents,
                    MonthsRemaining = project.MonthsRemaining,
                    TotalMonths = project.TotalMonths,
                    StartedAtTick = project.StartedAtTick
                });
            }

            if (world.Has<FamilyInvitation>(entity) && world.Has<NetworkId>(entity))
            {
                var invitation = world.Get<FamilyInvitation>(entity);
                var nid = world.Get<NetworkId>(entity);
                familyInvitations.Add(new PersistedFamilyInvitation
                {
                    NetworkId = nid.Value,
                    Id = invitation.Id,
                    FromGenosNetworkId = GetNetworkId(world, invitation.From),
                    ToGenosNetworkId = GetNetworkId(world, invitation.To),
                    Kind = invitation.Kind.ToString(),
                    Status = invitation.Status.ToString(),
                    CreatedTick = invitation.CreatedTick,
                    ExpiresTick = invitation.ExpiresTick
                });
            }

            if (world.Has<UtilityNetwork>(entity) && world.Has<NetworkId>(entity))
            {
                var network = world.Get<UtilityNetwork>(entity);
                var nid = world.Get<NetworkId>(entity);
                utilityNetworks.Add(new PersistedUtilityNetwork
                {
                    NetworkId = nid.Value,
                    Service = network.Service.ToString(),
                    Production = network.Production,
                    Capacity = network.Capacity,
                    Load = network.Load,
                    Reserve = network.Reserve,
                    State = network.State.ToString()
                });
            }

            if (world.Has<BuildingServiceLink>(entity) && world.Has<ServiceLinkOwner>(entity))
            {
                var link = world.Get<BuildingServiceLink>(entity);
                var serviceOwner = world.Get<ServiceLinkOwner>(entity);
                serviceLinks.Add(new PersistedServiceLink
                {
                    NetworkId = GetNetworkId(world, entity),
                    BuildingNetworkId = GetNetworkId(world, serviceOwner.Building),
                    UtilityNetworkId = GetNetworkId(world, link.Network),
                    Service = link.Service.ToString(),
                    Demand = link.Demand,
                    Connected = link.Connected,
                    Priority = link.Priority
                });
            }

            if (world.Has<HouseholdMeter>(entity))
            {
                var meter = world.Get<HouseholdMeter>(entity);
                householdMeters.Add(new PersistedHouseholdMeter
                {
                    HouseholdNetworkId = GetNetworkId(world, entity),
                    WaterUsage = meter.WaterUsage,
                    ElectricityUsage = meter.ElectricityUsage,
                    WaterLevel = meter.WaterLevel.ToString(),
                    ElectricityLevel = meter.ElectricityLevel.ToString(),
                    ArrearsCents = meter.Arrears.Cents,
                    LastReadingTick = meter.LastReadingTick,
                    ConsecutivePoorMonths = meter.ConsecutivePoorMonths,
                    LastCutOffTick = meter.LastCutOffTick
                });
            }

            if (world.Has<StoreInventory>(entity) && world.Has<StoreStockLink>(entity))
            {
                var inventory = world.Get<StoreInventory>(entity);
                var link = world.Get<StoreStockLink>(entity);
                storeInventories.Add(new PersistedStoreInventory
                {
                    NetworkId = GetNetworkId(world, entity),
                    StoreNetworkId = GetNetworkId(world, link.Store),
                    ItemIndex = inventory.ItemIndex,
                    Stock = inventory.Stock,
                    CurrentPriceCents = inventory.CurrentPrice.Cents,
                    LastRestockTick = inventory.LastRestockTick
                });
            }

            if (world.Has<NutritionState>(entity))
            {
                var nutritionState = world.Get<NutritionState>(entity);
                nutrition.Add(new PersistedNutrition
                {
                    GenosNetworkId = GetNetworkId(world, entity),
                    Balance = nutritionState.Balance,
                    ConsecutivePoorDays = nutritionState.ConsecutivePoorDays,
                    LastMealTick = nutritionState.LastMealTick
                });
            }
        }

        private void CaptureGenos(Entity entity)
        {
            if (!world.Has<GenName>(entity) ||
                !world.Has<Needs>(entity) ||
                !world.Has<Alive>(entity) ||
                !world.Has<NetworkId>(entity))
            {
                return;
            }

            var name = world.Get<GenName>(entity);
            var needs = world.Get<Needs>(entity);
            var alive = world.Get<Alive>(entity);
            var nid = world.Get<NetworkId>(entity);
            var action = world.Has<CurrentAction>(entity)
                ? world.Get<CurrentAction>(entity)
                : new CurrentAction(ActionType.Idle, 0f);

            var genos = new PersistedGenos
            {
                Name = name.Name,
                Age = alive.Age,
                NetworkId = nid.Value,
                Hunger = needs.Hunger,
                Energy = needs.Energy,
                Hygiene = needs.Hygiene,
                Bladder = needs.Bladder,
                ActionType = action.Type.ToString(),
                TimeRemaining = action.TimeRemaining
            };

            if (world.TryGet<Traits>(entity, out var traits))
            {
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

            if (world.TryGet<BirthRecord>(entity, out var record))
            {
                genos.BirthPregnancyNetworkId = record.PregnancyNetworkId;
                genos.BirthTick = record.BornTick;
            }

            if (world.TryGet<JobSeeker>(entity, out var js))
            {
                genos.IsLookingForWork = js.IsLookingForWork;
                genos.DesiredSalaryCents = js.DesiredSalary.Cents;
            }

            if (world.TryGet<Location>(entity, out var location))
            {
                genos.X = location.Position.X;
                genos.Y = location.Position.Y;
            }

            if (world.TryGet<TilePosition>(entity, out var position))
            {
                genos.HasTilePosition = true;
                genos.TileX = position.Tile.X;
                genos.TileY = position.Tile.Y;
            }

            if (world.TryGet<MoveTarget>(entity, out var target))
            {
                genos.HasMoveTarget = target.HasTarget;
                genos.MoveTargetX = target.Tile.X;
                genos.MoveTargetY = target.Tile.Y;
            }

            if (world.TryGet<MovementState>(entity, out var movement))
            {
                genos.MoveFromX = movement.From.X;
                genos.MoveFromY = movement.From.Y;
                genos.MoveToX = movement.To.X;
                genos.MoveToY = movement.To.Y;
                genos.MoveProgress = movement.Progress;
                genos.SubTileX = movement.IsMoving
                    ? movement.From.X + (movement.To.X - movement.From.X) * movement.Progress
                    : 0f;
                genos.SubTileY = movement.IsMoving
                    ? movement.From.Y + (movement.To.Y - movement.From.Y) * movement.Progress
                    : 0f;
            }

            if (world.TryGet<PlayerControlled>(entity, out var pc))
                genos.PlayerId = pc.PlayerId;

            if (world.TryGet<Wallet>(entity, out var wallet))
            {
                genos.HasWallet = true;
                genos.WalletBalanceCents = wallet.Balance.Cents;
            }

            if (world.TryGet<SavingsAccount>(entity, out var savings))
                genos.SavingsBalanceCents = savings.Balance.Cents;

            if (world.TryGet<ConsumptionState>(entity, out var consumption))
            {
                genos.UnmetDemandCents = consumption.UnmetDemand.Cents;
                genos.LastSpendCents = consumption.LastCycleSpent.Cents;
                genos.ConsumptionLifetimeCents = consumption.LifetimeSpent.Cents;
            }

            if (world.TryGet<PensionAccount>(entity, out var pension))
            {
                genos.PensionEmployeeCents = pension.EmployeeContributions.Cents;
                genos.PensionEmployerCents = pension.EmployerContributions.Cents;
                genos.PensionCycles = pension.ContributingCycles;
            }

            if (world.TryGet<Employee>(entity, out var employee))
            {
                genos.EmployerNetworkId = GetNetworkId(world, employee.Company);
                genos.OfficeNetworkId = GetNetworkId(world, employee.Office);
                genos.Position = employee.Position;
                genos.SalaryCents = employee.SalaryPerCycle.Cents;
                genos.Seniority = employee.Seniority.ToString();
                genos.HiredAtTick = employee.HiredAtTick;
                genos.WagePaidDay = world.TryGet<WageDay>(entity, out var wageDay) ? wageDay.LastPaidDay : 0;
            }

            if (world.TryGet<WageClaim>(entity, out var claim))
            {
                genos.ClaimCompanyNetworkId = GetNetworkId(world, claim.Company);
                genos.UnpaidGrossCents = claim.UnpaidGross.Cents;
                genos.UnpaidNetCents = claim.UnpaidNet.Cents;
                genos.SeveranceCents = claim.Severance.Cents;
                genos.ClaimCycles = claim.CyclesInArrears;
                genos.ClaimFirstTick = claim.FirstMissedTick;
            }

            if (world.TryGet<Lifecycle>(entity, out var lifecycle))
            {
                genos.Stage = lifecycle.Stage.ToString();
                genos.AgeTicks = lifecycle.AgeTicks;
                genos.StageEnteredTick = lifecycle.StageEnteredTick;
                genos.StageCause = lifecycle.LastCause.ToString();
                genos.LastAgedTick = lifecycle.LastAgedTick;
                genos.MaxAgeFlagged = lifecycle.MaxAgeFlagged;
            }

            if (world.TryGet<SkillProfile>(entity, out var profile))
            {
                genos.SkillProgramming = profile.Programming;
                genos.SkillArt = profile.Art;
                genos.SkillCooking = profile.Cooking;
                genos.SkillMedical = profile.Medical;
                genos.SkillEngineering = profile.Engineering;
                genos.SkillSales = profile.Sales;
            }

            if (world.TryGet<Health>(entity, out var health))
            {
                genos.HealthValue = health.Value;
                genos.HealthDeclineRate = health.DeclineRate;
                genos.HealthLastCareTick = health.LastCareTick;
                genos.ChronicConditions = health.ChronicConditions;
            }

            if (world.TryGet<Enrollment>(entity, out var enrollment))
            {
                genos.EnrollmentSchoolNetworkId = GetNetworkId(world, enrollment.School);
                genos.EnrollmentAttendance = enrollment.Attendance;
                genos.EnrollmentMonths = enrollment.MonthsAttended;
                genos.IsUnenrolled = enrollment.IsUnenrolled;
            }

            if (world.TryGet<EmploymentRecord>(entity, out var employmentRecord))
            {
                genos.EmploymentAttendance = employmentRecord.Attendance;
                genos.EmploymentPerformance = employmentRecord.Performance;
                genos.EmploymentTenureCycles = employmentRecord.TenureCycles;
                genos.EmploymentWarnings = employmentRecord.Warnings;
                genos.EmploymentShiftsCompleted = employmentRecord.ShiftsCompleted;
                genos.EmploymentShiftsExpected = employmentRecord.ShiftsExpected;
                genos.EmploymentInterruptions = employmentRecord.Interruptions;
                genos.EmploymentConsecutiveLowMonths = employmentRecord.ConsecutiveLowMonths;
                genos.EmploymentHighPerformanceMonths = employmentRecord.HighPerformanceMonths;
                genos.EmploymentLastReviewTick = employmentRecord.LastReviewTick;
            }

            if (world.TryGet<WorkSchedule>(entity, out var schedule))
            {
                genos.WorkOfficeNetworkId = GetNetworkId(world, schedule.Office);
                genos.IsAtWork = schedule.IsAtWork;
                genos.ShiftTicksRemaining = schedule.ShiftTicksRemaining;
                genos.LastShiftStartTick = schedule.LastShiftStartTick;
                genos.LastShiftEndTick = schedule.LastShiftEndTick;
                genos.WorkShiftsCompleted = schedule.ShiftsCompleted;
                genos.WorkShiftsInterrupted = schedule.ShiftsInterrupted;
            }

            if (world.TryGet<RetirementIncome>(entity, out var income))
            {
                genos.RetirementMonthlyCents = income.MonthlyPension.Cents;
                genos.RetirementStartedTick = income.StartedTick;
                genos.RetirementReduced = income.Reduced;
                genos.RetirementMeansTested = income.MeansTested;
                genos.RetirementFund = income.FundReference;
            }

            if (world.TryGet<UnemploymentRecord>(entity, out var unemployment))
            {
                genos.UnemploymentStartedTick = unemployment.StartedTick;
                genos.UnemploymentBenefitCents = unemployment.BenefitPerCycle.Cents;
                genos.UnemploymentCyclesClaimed = unemployment.CyclesClaimed;
                genos.UnemploymentMaxCycles = unemployment.MaxCycles;
                genos.UnemploymentEligible = unemployment.Eligible;
                genos.UnemploymentUnpaidCycles = unemployment.UnpaidCycles;
            }

            if (world.TryGet<Dead>(entity, out var dead))
            {
                genos.IsDead = true;
                genos.DeathTick = dead.Tick;
                genos.DeathCause = dead.Cause.ToString();
            }

            genoses.Add(genos);
            genosDocuments.Add((entity, genos));
        }

        /// <summary>
        /// Runs once, on the final slice, still under the world lock: closes the
        /// cross-entity aggregates (open seats per posting, a genos' household) and copies
        /// the scalar state that is not per-entity.
        /// </summary>
        private void Complete()
        {
            var economy = owner.EconomyUnlocked!;

            foreach (var (postingEntity, posting, nid) in postingCandidates)
            {
                postings.Add(new PersistedPosting
                {
                    NetworkId = nid.Value,
                    CompanyNetworkId = GetNetworkId(world, posting.Company),
                    OfficeNetworkId = GetNetworkId(world, posting.Office),
                    Position = posting.Position,
                    SalaryCents = posting.SalaryPerCycle.Cents,
                    Requirements = (int)posting.Requirements,
                    OpenSeats = openSeatsByPosting.GetValueOrDefault(postingEntity),
                    TotalSeats = posting.TotalSeats,
                    PostedAtTick = posting.PostedAtTick,
                    IsClosed = posting.IsClosed
                });
            }

            foreach (var (genosEntity, genos) in genosDocuments)
            {
                if (!economy.Housing.HouseholdByGenos.TryGetValue(genosEntity, out var householdEntity))
                    continue;
                if (!world.IsAlive(householdEntity) || !world.Has<Household>(householdEntity))
                    continue;

                var household = world.Get<Household>(householdEntity);
                genos.HouseholdNetworkId = GetNetworkId(world, householdEntity);
                genos.HouseholdUnitNetworkId = GetNetworkId(world, household.Unit);
                genos.Tenure = household.Tenure.ToString();
                if (world.IsAlive(household.Unit) && world.Has<HousingUnit>(household.Unit))
                    genos.HousingTier = world.Get<HousingUnit>(household.Unit).Tier.ToString();
            }

            var loans = new List<PersistedLoan>();
            foreach (var loan in economy.Loans.Loans)
            {
                loans.Add(new PersistedLoan
                {
                    LoanId = loan.LoanId,
                    CompanyNetworkId = loan.CompanyNetworkId,
                    PrincipalCents = loan.Principal.Cents,
                    OutstandingCents = loan.Outstanding.Cents,
                    AnnualRate = loan.AnnualRate,
                    TermCycles = loan.TermCycles,
                    CyclesRemaining = loan.CyclesRemaining,
                    PaymentPerCycleCents = loan.PaymentPerCycle.Cents,
                    State = loan.State.ToString(),
                    MissedPayments = loan.MissedPayments,
                    IssuedAtTick = loan.IssuedAtTick
                });
            }

            var metricHistory = economy.MetricHistory.Select(snapshot => new PersistedEconomySnapshot
            {
                Tick = snapshot.Tick,
                Year = snapshot.Year,
                HouseholdCashCents = snapshot.HouseholdCash.Cents,
                HouseholdSavingsCents = snapshot.HouseholdSavings.Cents,
                CompanyCashCents = snapshot.CompanyCash.Cents,
                CompanyDebtCents = snapshot.CompanyDebt.Cents,
                PensionFundCents = snapshot.PensionFund.Cents,
                GovernmentFundCents = snapshot.GovernmentFund.Cents,
                BankFundsCents = snapshot.BankFunds.Cents,
                TotalMoneySupplyCents = snapshot.TotalMoneySupply.Cents,
                WagesPaidCents = snapshot.WagesPaidThisYear.Cents,
                RevenueCents = snapshot.RevenueThisYear.Cents,
                TaxCents = snapshot.TaxThisYear.Cents,
                BasicIncomeCents = snapshot.BasicIncomeThisYear.Cents,
                ArrearsCents = snapshot.Arrears.Cents,
                UnemploymentRate = snapshot.UnemploymentRate,
                VacancyRate = snapshot.VacancyRate,
                WageShare = snapshot.WageShare,
                ProfitShare = snapshot.ProfitShare,
                Gini = snapshot.Gini,
                HomelessHouseholds = snapshot.HomelessHouseholds,
                BankruptCompanies = snapshot.BankruptCompanies,
                CompanyFailureRate = snapshot.CompanyFailureRate
            }).ToList();

            var pendingRevenue = new List<PersistedPendingRevenue>();
            foreach (var (company, revenue) in economy.PendingRevenue)
            {
                var companyNetworkId = GetNetworkId(world, company);
                foreach (var spend in revenue.Spends)
                {
                    pendingRevenue.Add(new PersistedPendingRevenue
                    {
                        CompanyNetworkId = companyNetworkId,
                        GenosNetworkId = spend.GenosNetworkId,
                        Category = spend.Category,
                        AmountCents = spend.Amount.Cents,
                        Tick = spend.Tick
                    });
                }
            }

            var housingMetricHistory = economy.Housing.MetricHistory.Select(snapshot => new PersistedHousingSnapshot
            {
                Tick = snapshot.Tick,
                Year = snapshot.Year,
                Properties = snapshot.Properties,
                Units = snapshot.Units,
                OccupiedUnits = snapshot.OccupiedUnits,
                VacantUnits = snapshot.VacantUnits,
                ShelterBeds = snapshot.ShelterBeds,
                ShelteredHouseholds = snapshot.ShelteredHouseholds,
                HomelessHouseholds = snapshot.HomelessHouseholds,
                OvercrowdedUnits = snapshot.OvercrowdedUnits,
                UnitsBelowCondition = snapshot.UnitsBelowCondition,
                VacancyRate = snapshot.VacancyRate,
                RentIndex = snapshot.RentIndex,
                RentRollCents = snapshot.RentRoll.Cents,
                RentCollectedCents = snapshot.RentCollected.Cents,
                RentArrearsCents = snapshot.RentArrears.Cents,
                UtilityArrearsCents = snapshot.UtilityArrears.Cents,
                UpkeepPaidCents = snapshot.UpkeepPaid.Cents,
                EvictionsThisYear = snapshot.EvictionsThisYear,
                ConstructionUnits = snapshot.ConstructionUnits,
                MedianRentBurden = snapshot.MedianRentBurden,
                ShelterOccupancy = snapshot.ShelterOccupancy
            }).ToList();

            var market = economy.Housing.Market;
            var housingMarket = new PersistedHousingMarket
            {
                Index = market.Index,
                LastUpdatedTick = market.LastUpdatedTick,
                EvictionsThisYear = market.EvictionsThisYear,
                MovesThisYear = market.MovesThisYear,
                CompletionsThisYear = market.CompletionsThisYear,
                RentCollectedThisMonthCents = market.RentCollectedThisMonth.Cents,
                UtilityCollectedThisMonthCents = market.UtilityCollectedThisMonth.Cents,
                UpkeepPaidThisMonthCents = market.UpkeepPaidThisMonth.Cents,
                RentCollectedThisYearCents = market.RentCollectedThisYear.Cents,
                UtilityCollectedThisYearCents = market.UtilityCollectedThisYear.Cents,
                UpkeepPaidThisYearCents = market.UpkeepPaidThisYear.Cents
            };
            var districts = market.DistrictCapacity.Keys
                .Union(market.DistrictUnits.Keys, StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase);
            foreach (var district in districts)
            {
                housingMarket.Districts.Add(new PersistedDistrict
                {
                    Name = district,
                    Capacity = market.CapacityFor(district),
                    Units = market.UnitsIn(district)
                });
            }

            var lifecycleMetrics = economy.Life.MetricHistory.Select(snapshot => new PersistedPopulationSnapshot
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
                DeathCauses = snapshot.DeathCauses.Select(cause => new PersistedDeathCauseCount
                {
                    Cause = cause.Cause,
                    Count = cause.Count
                }).ToList(),
                BirthsThisYear = snapshot.BirthsThisYear,
                BirthRate = snapshot.BirthRate,
                NaturalChange = snapshot.NaturalChange,
                NetMigration = snapshot.NetMigration,
                ReplacementRate = snapshot.ReplacementRate,
                Children = snapshot.Children,
                ChildrenUnderSchoolAge = snapshot.ChildrenUnderSchoolAge,
                AverageHouseholdSize = snapshot.AverageHouseholdSize,
                Orphans = snapshot.Orphans,
                StateCareChildren = snapshot.StateCareChildren,
                GuardianCoverage = snapshot.GuardianCoverage,
                MinorTrustTotalCents = snapshot.MinorTrustTotal.Cents,
                InheritancePaidCents = snapshot.InheritancePaidThisYear.Cents,
                TrustReleasedCents = snapshot.TrustReleasedThisYear.Cents
            }).ToList();

            var mortalityLog = economy.Life.MortalityLog.Select(record => new PersistedMortalityRecord
            {
                Tick = record.Tick,
                GenosNetworkId = record.GenosNetworkId,
                Name = record.Name,
                Age = record.Age,
                Cause = record.Cause.ToString(),
                Wealth = record.Wealth
            }).ToList();

            var estateQueue = economy.Life.EstateQueue.Select(request => new PersistedEstateRequest
            {
                GenosNetworkId = request.GenosNetworkId,
                HouseholdNetworkId = GetNetworkId(world, request.Household),
                UnitNetworkId = GetNetworkId(world, request.Unit),
                OwnedUnitNetworkId = GetNetworkId(world, request.OwnedUnit),
                Tick = request.Tick,
                Name = request.Name,
                Age = request.Age,
                Cause = request.Cause.ToString(),
                Heirs = request.Heirs.Select(heir => GetNetworkId(world, heir)).Where(id => id != 0).ToList(),
                HouseholdRentArrears = request.HouseholdRentArrears,
                HouseholdUtilityArrears = request.HouseholdUtilityArrears
            }).ToList();

            var immigration = new PersistedImmigration
            {
                TargetPopulation = economy.Life.Immigration.TargetPopulation,
                Enabled = economy.Life.Immigration.Enabled,
                ArrivalsThisYear = economy.Life.ImmigrationState.ArrivalsThisYear,
                ArrivalBudget = economy.Life.ImmigrationState.ArrivalBudget,
                Year = economy.Life.ImmigrationState.Year,
                CancelledThisYear = economy.Life.ImmigrationState.CancelledThisYear,
                Paused = economy.Life.ImmigrationState.Paused,
                Pending = economy.Life.ImmigrationState.Pending.Select(pending => new PersistedPendingArrival
                {
                    Name = pending.Name,
                    Age = pending.Age,
                    QueuedTick = pending.QueuedTick,
                    ExpiresTick = pending.ExpiresTick,
                    SkillProgramming = pending.Profile.Programming,
                    SkillArt = pending.Profile.Art,
                    SkillCooking = pending.Profile.Cooking,
                    SkillMedical = pending.Profile.Medical,
                    SkillEngineering = pending.Profile.Engineering,
                    SkillSales = pending.Profile.Sales
                }).ToList()
            };

            var mapState = new PersistedMap();
            var persistedPlacements = new List<PersistedPlacement>();
            var mapContext = owner.MapContextUnlocked;
            if (mapContext is not null)
            {
                var options = mapContext.Options;
                var generated = mapContext.Generated;
                // Schema 21 (P1): persist the explicit generator SPEC, the chunk store's edits and a
                // POINTER to the world's stored tile plane — never the tiles. A 16000x16000 tile array
                // would be ~1 GB and its run payload ~10–20 MB; the plane lives in map_planes, one row
                // per world identity, written when the ground is created or changed, and this capture
                // only names it (identity + encoding version + extent + payload digest).
                mapState = PersistedMapCodec.Capture(
                    new PersistedMap { Version = mapContext.Version },
                    options,
                    mapContext.GenerationOptions,
                    generated,
                    owner.MapPlaneReferenceUnlocked);

                foreach (var pair in mapContext.Map.Placements.OrderBy(pair => pair.Key.Value))
                {
                    var placement = pair.Value;
                    persistedPlacements.Add(new PersistedPlacement
                    {
                        NetworkId = pair.Key.Value,
                        Kind = placement.Kind.ToString(),
                        X = placement.Anchor.X,
                        Y = placement.Anchor.Y,
                        Width = placement.Footprint.Width,
                        Height = placement.Footprint.Height,
                        EntryX = placement.Entry.X,
                        EntryY = placement.Entry.Y,
                        Rotation = placement.Rotation
                    });
                }
            }

            var playerProfiles = new List<PersistedPlayerProfile>();
            var playerLives = new List<PersistedPlayerLife>();
            var playerRegistry = owner.PlayerRegistryUnlocked;
            foreach (var profile in playerRegistry.All().OrderBy(p => p.PlayerId, StringComparer.Ordinal))
            {
                playerProfiles.Add(new PersistedPlayerProfile
                {
                    PlayerId = profile.PlayerId,
                    GenosNetworkId = profile.LastGenosNetworkId,
                    ContinuationPolicy = profile.ContinuationPolicy.ToString(),
                    AwaitingContinuation = profile.AwaitingContinuation,
                    Observer = profile.Observer,
                    CreatedTick = profile.CreatedTick,
                    LastActionTick = profile.LastActionTick,
                    LastSequence = profile.LastSequence,
                    LastGenosName = profile.LastGenosName,
                    LastGenosAge = profile.LastGenosAge,
                    LastGenosTraits = profile.LastGenosTraits,
                    LastGenosHouseholdNetworkId = profile.LastGenosHouseholdNetworkId,
                    LastGenosDeathTick = profile.LastGenosDeathTick,
                    PendingRespawnGenosNetworkId = profile.PendingRespawnGenosNetworkId
                });

                var genosEntity = profile.ControlledGenos;
                if (genosEntity == Entity.Null || !world.IsAlive(genosEntity) || !world.Has<NetworkId>(genosEntity))
                    continue;

                var life = new PersistedPlayerLife
                {
                    GenosNetworkId = world.Get<NetworkId>(genosEntity).Value
                };

                if (world.Has<PlayerEmployment>(genosEntity))
                {
                    var employment = world.Get<PlayerEmployment>(genosEntity);
                    life.HasEmployment = true;
                    life.EmploymentOfficeNetworkId = GetNetworkId(world, employment.Office);
                    life.HiredTick = employment.HiredTick;
                    life.LastAttendedTick = employment.LastAttendedTick;
                    life.ConsecutiveMissedShifts = employment.ConsecutiveMissedShifts;
                    life.EmploymentSource = employment.Source.ToString();
                    life.AttendedThisMonth = employment.AttendedThisMonth;
                }

                if (world.Has<PlayerHousing>(genosEntity))
                {
                    var lease = world.Get<PlayerHousing>(genosEntity);
                    life.HouseholdNetworkId = GetNetworkId(world, lease.Household);
                    life.UnitNetworkId = GetNetworkId(world, lease.Unit);
                    life.LeaseStartTick = lease.LeaseStartTick;
                    life.DepositCents = lease.Deposit.Cents;
                    life.LeaseActive = lease.LeaseActive;
                }

                if (world.Has<PlayerJobOffer>(genosEntity))
                {
                    var offer = world.Get<PlayerJobOffer>(genosEntity);
                    life.JobOfferId = offer.OfferId;
                    life.JobOfferPostingNetworkId = GetNetworkId(world, offer.Posting);
                    life.JobOfferOfficeNetworkId = GetNetworkId(world, offer.Office);
                    life.JobOfferPosition = offer.Position;
                    life.JobOfferSalaryCents = offer.SalaryPerCycle.Cents;
                    life.JobOfferCreatedTick = offer.CreatedTick;
                    life.JobOfferExpiresTick = offer.ExpiresTick;
                }

                if (world.Has<PlayerLeaseOffer>(genosEntity))
                {
                    var offer = world.Get<PlayerLeaseOffer>(genosEntity);
                    life.LeaseOfferId = offer.OfferId;
                    life.LeaseOfferUnitNetworkId = GetNetworkId(world, offer.Unit);
                    life.LeaseOfferPropertyNetworkId = GetNetworkId(world, offer.Property);
                    life.LeaseOfferRentCents = offer.MonthlyRent.Cents;
                    life.LeaseOfferCreatedTick = offer.CreatedTick;
                    life.LeaseOfferExpiresTick = offer.ExpiresTick;
                }

                var pantryOwner = genosEntity;
                if (life.HouseholdNetworkId != 0 &&
                    networkIds.TryGetEntity(new NetworkId(life.HouseholdNetworkId), out var pantryHousehold) &&
                    world.IsAlive(pantryHousehold))
                {
                    pantryOwner = pantryHousehold;
                }
                if (world.IsAlive(pantryOwner) && world.Has<HouseholdPantry>(pantryOwner))
                {
                    var pantry = world.Get<HouseholdPantry>(pantryOwner);
                    life.FoodUnits = pantry.FoodUnits;
                    life.HouseholdGoods = pantry.HouseholdGoods;
                    life.LastPurchaseTick = pantry.LastPurchaseTick;
                }

                playerLives.Add(life);
            }

            // P1f: the social collections below are still written (P2 removes them) and no longer read at load.
            // Every entry here is now also stated by a fact: an edge by social_edge_formed/removed folded onto each
            // player's document, a request by social_request_created/answered onto its own document, a restriction
            // by social_restriction_applied/lifted, and a privacy setting by social_settings_changed.
            var socialSnapshot = owner.SocialGraphUnlocked.Export();
            var socialEdges = socialSnapshot.Edges
                .Select(edge => new PersistedSocialEdge
                {
                    FromPlayerId = edge.FromPlayerId,
                    ToPlayerId = edge.ToPlayerId,
                    Kind = edge.Kind,
                    SinceTick = edge.SinceTick,
                    Source = edge.Source
                })
                .ToList();
            var socialRequests = socialSnapshot.Requests
                .Select(request => new PersistedSocialRequest
                {
                    Id = request.Id,
                    FromPlayerId = request.FromPlayerId,
                    ToPlayerId = request.ToPlayerId,
                    Kind = request.Kind,
                    Status = request.Status,
                    CreatedTick = request.CreatedTick,
                    ExpiresTick = request.ExpiresTick
                })
                .ToList();
            var socialRestrictions = socialSnapshot.Restrictions
                .Select(restriction => new PersistedSocialRestriction
                {
                    ActionId = restriction.ActionId,
                    PlayerId = restriction.PlayerId,
                    UntilTick = restriction.UntilTick,
                    ChatBlocked = restriction.ChatBlocked,
                    ActivityBlocked = restriction.ActivityBlocked,
                    InvitationsBlocked = restriction.InvitationsBlocked,
                    Reason = restriction.Reason,
                    CreatedTick = restriction.CreatedTick
                })
                .ToList();
            var socialPrivacy = owner.SocialPrivacyUnlocked;
            if (socialPrivacy is not null)
            {
                foreach (var profile in playerRegistry.All())
                    socialPrivacy.For(profile.PlayerId);
            }
            var socialSettings = socialPrivacy?.Export()
                .Select(setting => new PersistedSocialSettings
                {
                    PlayerId = setting.PlayerId,
                    ShowDisplayName = setting.ShowDisplayName,
                    AllowNearbyForNonFriends = setting.AllowNearbyForNonFriends,
                    FriendsOnlyMessages = setting.FriendsOnlyMessages
                })
                .ToList() ?? [];
            var relationshipInvitations = owner.PlayerRelationshipsUnlocked?.ExportInvitations()
                .Select(invitation => new PersistedPlayerRelationshipInvitation
                {
                    Id = invitation.Id,
                    FromPlayerId = invitation.FromPlayerId,
                    ToPlayerId = invitation.ToPlayerId,
                    Kind = invitation.Kind.ToString(),
                    Status = invitation.Status.ToString(),
                    CreatedTick = invitation.CreatedTick,
                    ExpiresTick = invitation.ExpiresTick
                })
                .ToList() ?? [];

            State = new PersistedWorldState
            {
                SchemaVersion = PersistedWorldState.CurrentSchemaVersion,
                Tick = pinnedTick,
                RandomSeed = economy.Random.Seed,
                BalanceBackfilled = true,
                EconomyOptions = economy.Options,
                HousingOptions = economy.HousingOptions,
                GeneticsOptions = economy.Genetics,
                RelationshipOptions = owner.RelationshipOptionsUnlocked,
                ReproductionOptions = owner.ReproductionOptionsUnlocked,
                FamilyHousingPolicy = owner.FamilyHousingPolicyUnlocked,
                InheritanceOptions = owner.InheritanceOptionsUnlocked,
                GuardianshipOptions = owner.GuardianshipOptionsUnlocked,
                AttractionModelVersion = AttractionCoefficients.CurrentVersion,
                Map = mapState,
                Placements = persistedPlacements,
                HousingMigrated = true,
                LifecycleMigrated = true,
                Schools = schools,
                LifecycleMetricHistory = lifecycleMetrics,
                MortalityLog = mortalityLog,
                EstateQueue = estateQueue,
                Immigration = immigration,
                PlayerProfiles = playerProfiles,
                PlayerLives = playerLives,
                FamilyInvitations = familyInvitations,
                SocialEdges = socialEdges,
                SocialRequests = socialRequests,
                SocialSettings = socialSettings,
                SocialRestrictions = socialRestrictions,
                PlayerRelationshipInvitations = relationshipInvitations,
                UtilityNetworks = utilityNetworks,
                ServiceLinks = serviceLinks,
                HouseholdMeters = householdMeters,
                StoreInventories = storeInventories,
                Nutrition = nutrition,
                GroceryCatalogVersion = GroceryCatalog.Version,
                Genoses = genoses,
                Companies = companies,
                Offices = offices,
                Postings = postings,
                Applications = applications,
                Loans = loans,
                PendingRevenue = pendingRevenue,
                MetricHistory = metricHistory,
                Properties = properties,
                HousingUnits = housingUnits,
                Households = households,
                HouseholdMembers = householdMembers,
                Relationships = relationships,
                Pregnancies = pregnancies,
                Trusts = trusts,
                StateCare = stateCare,
                ConstructionProjects = constructionProjects,
                HousingMetricHistory = housingMetricHistory,
                HousingMarket = housingMarket,
                Fiscal = new PersistedFiscal
                {
                    GovernmentBalanceCents = economy.Government.Balance.Cents,
                    IncomeTaxCollectedCents = economy.Government.IncomeTaxCollected.Cents,
                    CorporateTaxCollectedCents = economy.Government.CorporateTaxCollected.Cents,
                    BenefitsPaidCents = economy.Government.BenefitsPaid.Cents,
                    OfficeCostsCollectedCents = economy.Government.OfficeCostsCollected.Cents,
                    PensionBalanceCents = economy.Pension.Balance.Cents,
                    PensionContributionsCents = economy.Pension.ContributionsThisCycle.Cents,
                    BankBalanceCents = economy.Bank.Balance.Cents,
                    BankInterestPoolCents = economy.Bank.InterestPool.Cents,
                    WagesPaidThisYearCents = economy.WagesPaidThisYear.Cents,
                    RevenueThisYearCents = economy.RevenueThisYear.Cents,
                    TaxThisYearCents = economy.TaxThisYear.Cents,
                    BasicIncomeThisYearCents = economy.BasicIncomeThisYear.Cents,
                    ConsumptionThisYearCents = economy.ConsumptionThisYear.Cents,
                    CompaniesFailedThisYear = economy.CompaniesFailedThisYear
                }
            };

            Batch = batchBuilder?.Complete();
        }
    }
}
