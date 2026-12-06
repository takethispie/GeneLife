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

        private readonly List<PersistedSchool> schools = new();
        private readonly List<PersistedConstructionProject> constructionProjects = new();
        private readonly List<PersistedUtilityNetwork> utilityNetworks = new();
        private readonly List<PersistedServiceLink> serviceLinks = new();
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

        /// <summary>
        /// Runs once, on the final slice, still under the world lock: closes the
        /// cross-entity aggregates (open seats per posting, a genos' household) and copies
        /// the scalar state that is not per-entity.
        /// </summary>
        private void Complete()
        {
            var economy = owner.EconomyUnlocked!;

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

            var playerLives = new List<PersistedPlayerLife>();
            var playerRegistry = owner.PlayerRegistryUnlocked;
            foreach (var profile in playerRegistry.All().OrderBy(p => p.PlayerId, StringComparer.Ordinal))
            {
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

            // P2: the player-keyed relationship invitations are one of the ten collections the save still carries
            // because the load still reads them (no document covers them - see PersistedWorldState). The social
            // graph's own four collections, which used to be captured beside this one, are gone from the save.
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
                Immigration = immigration,
                PlayerLives = playerLives,
                PlayerRelationshipInvitations = relationshipInvitations,
                UtilityNetworks = utilityNetworks,
                ServiceLinks = serviceLinks,
                StoreInventories = storeInventories,
                Nutrition = nutrition,
                GroceryCatalogVersion = GroceryCatalog.Version,
                PendingRevenue = pendingRevenue,
                MetricHistory = metricHistory,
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
