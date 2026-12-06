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

public class SimulationEngine : IDisposable
{
    private World? world;
    private Metrics metrics = new();
    private EconomyContext? economy;
    /// <summary>
    /// A bounded history of the day's finished intervals, for the day ribbon's RECORDED lane
    /// (GDD ch.08 §8.5(4)). Transient process memory — no new persistence, no schema change.
    /// </summary>
    private readonly ScheduleEventLog scheduleLog = new();
    /// <summary>
    /// The per-genos, day-scoped action ledger behind GET /api/genos/{networkId}/day: the closed spans
    /// of the current in-game day plus the one in flight. Process memory, one day of data - the ribbon's
    /// timeline is a read model, not new persistence (see GenosActionLedgerStore).
    /// </summary>
    private readonly GenosActionLedgerStore actionLedgers = new();
    private MapContext? mapContext;
    private MovementIndex? movementIndex;
    private MapMetricsSystem? mapMetrics;
    private readonly ICommandQueue? commandQueue;
    private readonly Dictionary<string, long> lastIntentSequence = new(StringComparer.Ordinal);
    private readonly Dictionary<ulong, BuildingPlaced> emittedMapBuildings = new();
    private int emittedMapVersion;
    private MapSnapshot? cachedMapSnapshot;
    private MapSnapshotCacheKey cachedMapSnapshotKey;
    // The coarse overview is a pure function of the generator spec, so it is
    // computed once per world and reused until the spec hash changes.
    private MapOverview? cachedMapOverview;
    private string? cachedMapOverviewSpecHash;
    // The land-use raster is likewise a pure function of the generator spec (static terrain +
    // the pass-7 land-use model), so it too is computed once per world.
    private MapLandUse? cachedMapLandUse;
    private string? cachedMapLandUseSpecHash;
    private SimulationClock clock = SimulationClock.Default;
    private EmploymentIndex? employmentIndex;
    private RelationshipOptions relationshipOptions = RelationshipOptions.Default;
    private RelationshipIndex relationshipIndex = new();
    private RelationshipService? relationshipService;
    private Genelife.Family.PlayerRelationshipService? playerRelationships;
    private Genelife.Social.VenueService? venueService;
    private Genelife.Social.VenueActivityService? venueActivities;
    private RelationshipCache relationshipCache = new();
    private ReproductionOptions reproductionOptions = ReproductionOptions.Default;
    private FamilyHousingPolicy familyHousingPolicy = FamilyHousingPolicy.Default;
    private PregnancyIndex pregnancyIndex = new();
    private PregnancyService? pregnancyService;
    private NewbornFactory? newbornFactory;
    private InheritanceOptions inheritanceOptions = InheritanceOptions.Default;
    private GuardianshipOptions guardianshipOptions = GuardianshipOptions.Default;
    private TrustService? trustService;
    private GuardianshipService? guardianshipService;
    private SystemRegistry? systems;
    private bool isRunning;
    /// <summary>True while a restore is rebuilding the world; the tick stays idle (see Restore).</summary>
    private volatile bool restoring;
    private long tick;
    private WorldSnapshot? _latest;
    // The /api/data read model, refreshed off the tick thread on the snapshot consumer
    // (see GetWorldData). Null until the first publish or on a directly-driven engine.
    private WorldDataStatus? cachedWorldData;
    private int worldDataPublishCounter;
    // How many ticks one cached /api/data copy stays current. 10 ticks = 0.5 s at 20 Hz:
    // the payload carries its own tick and capturedAt, and the endpoint is an admin read,
    // not the client's draw path.
    private const int WorldDataPublishIntervalTicks = 10;
    // Two seconds: a cached /api/data older than this is rebuilt on the request path (a read
    // lock) rather than served, so a stalled consumer cannot freeze the payload.
    private const int WorldDataMaxStaleTicks = 40;
    // Appearance is a pure function of traits, age band and version. Snapshot
    // construction is the only writer, and it runs under the world lock (tick)
    // or the snapshot consumer's READ lock (t_7a31c312) — and read locks are
    // shared, so the /api/data consumer refreshing the cached copy and a request
    // path building genoses at the same time are two concurrent WRITERS. Plain
    // Dictionary storage corrupts there ("collection's state is no longer
    // correct") and 500s /api/data (t_ad8c2f18). Cleared on Initialize/Shutdown.
    // Reader/writer lock: the tick holds the write lock while it mutates the
    // world, and read-only accessors take the read lock so HTTP and broadcast
    // readers do not serialize against each other or against snapshot builds.
    private readonly ReaderWriterLockSlim @lock = new(LockRecursionPolicy.SupportsRecursion);

    private WriteLockScope WriteLock() => new(@lock);

    private ReadLockScope ReadLock() => new(@lock);

    private readonly struct WriteLockScope : IDisposable
    {
        private readonly ReaderWriterLockSlim gate;

        public WriteLockScope(ReaderWriterLockSlim gate)
        {
            this.gate = gate;
            gate.EnterWriteLock();
        }

        public void Dispose() => gate.ExitWriteLock();
    }

    private readonly struct ReadLockScope : IDisposable
    {
        private readonly ReaderWriterLockSlim gate;

        public ReadLockScope(ReaderWriterLockSlim gate)
        {
            this.gate = gate;
            gate.EnterReadLock();
        }

        public void Dispose() => gate.ExitReadLock();
    }

    /// <summary>
    /// Composition seams for the collaborators this engine delegates to. They are plain
    /// field reads: a collaborator is only ever called from inside a lock scope this class
    /// already holds, and it must never take one of its own (@lock is private to the engine).
    /// </summary>
    internal World? WorldUnlocked => world;
    internal EconomyContext? EconomyUnlocked => economy;
    internal long TickUnlocked => Volatile.Read(ref tick);
    internal void SetTick(long value) => tick = value;
    internal void EmitMapGeneratedUnlocked(long eventTick) => EmitMapGenerated(eventTick);
    internal void EmitAllMapBuildingsUnlocked(long eventTick) => EmitAllMapBuildings(eventTick);
    internal void RebuildMovementRequestsUnlocked() => RebuildMovementRequests();
    internal MapContext? MapContextUnlocked => mapContext;
    internal MapPlaneReference? MapPlaneReferenceUnlocked => currentMapPlane;
    internal MovementIndex? MovementIndexUnlocked => movementIndex;
    internal MapMetricsSystem? MapMetricsUnlocked => mapMetrics;
    internal EmploymentIndex? EmploymentIndexUnlocked => employmentIndex;
    internal PlayerRegistry PlayerRegistryUnlocked => playerRegistry;
    internal NetworkIdRegistry NetworkIdsUnlocked => networkIds;
    internal Genelife.Social.SocialGraphService SocialGraphUnlocked => socialGraph;
    internal Genelife.Social.SocialPrivacyRegistry? SocialPrivacyUnlocked => socialPrivacy;
    internal Genelife.Family.PlayerRelationshipService? PlayerRelationshipsUnlocked => playerRelationships;
    internal RelationshipOptions RelationshipOptionsUnlocked => relationshipOptions;
    internal ReproductionOptions ReproductionOptionsUnlocked => reproductionOptions;
    internal FamilyHousingPolicy FamilyHousingPolicyUnlocked => familyHousingPolicy;
    internal InheritanceOptions InheritanceOptionsUnlocked => inheritanceOptions;
    internal GuardianshipOptions GuardianshipOptionsUnlocked => guardianshipOptions;
    internal IWorldPersistence? WorldPersistenceUnlocked => worldPersistence;
    internal ScheduleEventLog ScheduleLogUnlocked => scheduleLog;
    internal GenosActionLedgerStore ActionLedgersUnlocked => actionLedgers;
    internal SimulationClock ClockState => clock;
    internal bool IsRunningUnlocked => Volatile.Read(ref isRunning);
    internal RelationshipIndex RelationshipIndexUnlocked => relationshipIndex;
    internal PlayerActionService? PlayerActionsUnlocked => playerActions;
    internal RelationshipCache RelationshipCacheUnlocked => relationshipCache;
    internal PregnancyIndex PregnancyIndexUnlocked => pregnancyIndex;
    internal Genelife.Social.VenueService? VenuesUnlocked => venueService;
    internal TrustService? TrustServiceUnlocked => trustService;
    internal Metrics MetricsUnlocked => metrics;
    internal SystemRegistry? SystemsUnlocked => systems;
    internal RelationshipService? RelationshipServiceUnlocked => relationshipService;
    internal ReproductionOptions ReproductionOptionsSeam => reproductionOptions;
    internal PregnancyService? PregnancyServiceUnlocked => pregnancyService;
    internal GuardianshipService? GuardianshipServiceUnlocked => guardianshipService;
    internal NewbornFactory? NewbornFactoryUnlocked => newbornFactory;
    internal static string[] ActionNamesArray => ActionNames;
    internal ulong? PlacedBuildingNetworkIdOf(World world, Entity entity) => PlacedBuildingNetworkId(world, entity);
    internal ICommandQueue? CommandQueueUnlocked => commandQueue;
    internal ConcurrentQueue<PlayerLifecycleNotice> PlayerLifecycleNoticesUnlocked => playerLifecycleNotices;
    internal ConcurrentDictionary<Guid, PlayerCommandResult> PlayerCommandResultsUnlocked => playerCommandResults;
    internal ConcurrentDictionary<string, ConcurrentQueue<PlayerCommandResult>> PlayerCommandAuditUnlocked => playerCommandAudit;
    internal ConcurrentDictionary<string, byte> DisconnectedPlayersUnlocked => disconnectedPlayers;
    internal Dictionary<string, long> LastIntentSequenceUnlocked => lastIntentSequence;
    internal Entity ResolvePlayerGenosForIntent(string playerId, ulong networkId) => ResolvePlayerGenos(playerId, networkId);
    internal PlayerRespawnStatus AttachRespawnChildForIntent(string playerId, PlayerProfile profile, Entity child) => AttachRespawnChild(playerId, profile, child);
    internal void EnqueueActionCatalogueNoticeForIntent(string playerId) => EnqueueActionCatalogueNotice(playerId);
    internal void RejectIntentForIntent(string playerId, long sequence, string code, string message) => RejectIntent(playerId, sequence, code, message);

    internal ILogger<SimulationEngine>? LoggerUnlocked => logger;

    /// <summary>The map's immutable-terrain read models: the manifest, the chunk page and the chunk-revision page the client draws from.</summary>
    private readonly MapTerrainReaders mapTerrainReaders;

    /// <summary>The per-building map read models: building status and its detail forms, health, viewport, the unplaced-building report and the revision counters.</summary>
    private readonly MapBuildingReaders mapBuildingReaders;

    /// <summary>The day-ribbon read models: the schedule lanes (scheduled / committed / recorded) and one genos's day ledger.</summary>
    private readonly DayTimelineQueries dayTimelineQueries;

    /// <summary>The economy and consumption read models: status, ledger, fiscal roll-up, metric history and the consumption pages.</summary>
    private readonly EconomyQueries economyQueries;

    /// <summary>The housing read models: status, properties with their units, households, rent roll, construction projects and the housing metric history.</summary>
    private readonly HousingQueries housingQueries;

    /// <summary>The player-facing read models: presence, appearance pages, causes, payslips, interior plans, households, the player overview/lives/life pages, invitations and the action catalogue.</summary>
    private readonly PlayerQueries playerQueries;
    private readonly HouseholdLedgerQueries householdLedgerQueries;

    /// <summary>The family read models: the family status page and its health/performance views, pregnancies, children, guardianships, household composition, the family genos pages, relationships and the attraction explanation.</summary>
    private readonly FamilyQueries familyQueries;

    /// <summary>The lifecycle and population read models: the lifecycle status and summary, the genos lifecycle page, schools, pensions, mortality and the population history.</summary>
    private readonly LifecycleQueries lifecycleQueries;

    /// <summary>Applies one AdminCommand to the world: the one place the operator vocabulary is interpreted. The engine's drain loop takes the write lock around each call; this class never takes it.</summary>
    private readonly AdminCommandExecutor adminPipeline;

    /// <summary>The player-intent drain: pulls queued intents, applies them to the world (move, use building, action), answers the waiting command and observes lifecycle events for the notices the client drains.</summary>
    private readonly PlayerIntentPipeline playerIntents;

    /// <summary>The per-tick snapshot rows and the draw read: genos and company snapshots for the cached world snapshot, and the published position rows the agents' draw is served from without taking the world lock.</summary>
    private readonly GenosSnapshotReadModels genosReadModels;

    /// <summary>The world rebuild behind <see cref="Restore"/>; called with the write lock held.</summary>
    private readonly WorldRestore worldRestore;

    /// <summary>A player's genos identity and spawn: resolving the genos bound to a player, its tile, creating one when the world has none, and the respawn-as-child path.</summary>
    private readonly PlayerIdentity playerIdentity;

    /// <summary>The periodic world-save state machine; the tick advances one slice per tick.</summary>
    private readonly WorldSnapshotCapture snapshotCapture;
private readonly NetworkIdRegistry networkIds = new();
    private readonly SnapshotHistory history = new();
    private Thread? snapshotThread;
    private CancellationTokenSource? snapshotCancellation;
    private AutoResetEvent? snapshotSignal;
    private int snapshotPending;
    // Serialises the snapshot-consumer start/stop handshake. The tick thread
    // starts the consumer (SignalSnapshotConsumer) while a stop request tears it
    // down (StopSnapshotConsumer); unguarded, a stop could observe a
    // published-but-unstarted thread and Join it (ThreadStateException) or read a
    // nulled cancellation source (NullReferenceException). See the soak guard
    // SimulationEngineSnapshotRaceTests.
    private readonly object snapshotConsumerGate = new();
    private readonly Action<SystemRunResult> recordSystemRun;
    private readonly ConcurrentQueue<EnqueuedCommand> queuedCommands = new();
    private readonly ConcurrentQueue<AdminCommand> adminCommands = new();
    private readonly ConcurrentQueue<IntentRejection> intentRejections = new();
    private readonly ConcurrentQueue<PlayerLifecycleNotice> playerLifecycleNotices = new();

    /// <summary>
    /// P1f: the social graph's facts. Its decision points run on HTTP request threads — an accepted friend
    /// request, a privacy change, a moderator's mute — while the outbound event channel is single-writer and that
    /// writer is this tick loop. The sink is the queue between the two, the same shape the queued commands and
    /// admin commands already have: the request thread enqueues, <see cref="DrainSocialFacts"/> takes them in the
    /// tick, and the channel keeps one writer.
    /// </summary>
    private readonly Genelife.Social.SocialFactSink socialFacts = new();
    private int loggedDroppedSocialFacts;
    private readonly ConcurrentDictionary<Guid, CommandResult> commandResults = new();
    private readonly ConcurrentDictionary<Guid, byte> seenAdminCommands = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<CommandResult>> adminWaiters = new();
    private readonly Channel<object> outboundEvents = Channel.CreateBounded<object>(
        new BoundedChannelOptions(50_000)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = true
        });
    private long droppedEventCount;
    private readonly List<object> tickEvents = new(4096);
    private readonly HashSet<Guid> processedMessageIds = new(1024);
    private readonly PlayerRegistry playerRegistry = new();
    private PlayerActionService? playerActions;
    private readonly ConcurrentDictionary<Guid, PlayerCommandResult> playerCommandResults = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<PlayerCommandResult>> playerCommandAudit =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> pendingPlayerCommands = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> disconnectedPlayers = new(StringComparer.Ordinal);

    // Positive presence: a player is here only after MarkPlayerConnected. The
    // Absent marker (and therefore whether a player's genos runs the AI) is DERIVED
    // from this set by PlayerPresenceSystem, so a world load, a never-connected
    // player and an heir attached to an away player are all absent without anyone
    // having to remember to set a flag.
    private readonly ConcurrentDictionary<string, byte> connectedPlayers = new(StringComparer.Ordinal);
    private const int MaxPendingPlayerCommands = 8;
    internal const int MaxAuditRowsPerPlayer = 50;
    private readonly IEventConsumerProbe? eventConsumerProbe;
    private readonly IWorldPersistence? worldPersistence;
    private readonly ILogger<SimulationEngine>? logger;
    private readonly Genelife.Social.SocialGraphService socialGraph;
    private readonly Genelife.Social.VenueOptions venueOptions;
    private readonly Genelife.Api.Auth.IConnectionRegistry? connections;
    private readonly Genelife.Social.SocialPrivacyRegistry? socialPrivacy;
    private static readonly string[] ActionNames = Enum.GetNames<ActionType>();

    public SimulationEngine(
        IWorldPersistence? worldPersistence = null,
        IEventConsumerProbe? eventConsumerProbe = null,
        ICommandQueue? commandQueue = null,
        Genelife.Social.SocialGraphService? socialGraph = null,
        Genelife.Social.VenueOptions? venueOptions = null,
        Genelife.Api.Auth.IConnectionRegistry? connections = null,
        Genelife.Social.SocialPrivacyRegistry? socialPrivacy = null,
        ILogger<SimulationEngine>? logger = null)
    {
        this.worldPersistence = worldPersistence;
        this.eventConsumerProbe = eventConsumerProbe;
        this.logger = logger;
        this.commandQueue = commandQueue;
        this.socialGraph = socialGraph ?? new Genelife.Social.SocialGraphService();
        this.venueOptions = venueOptions ?? new Genelife.Social.VenueOptions();
        this.venueOptions.Validate();
        this.connections = connections;
        this.socialPrivacy = socialPrivacy;
        recordSystemRun = result =>
            metrics.RecordSystem(result.Name, result.Milliseconds, result.AllocatedBytes);
        snapshotCapture = new WorldSnapshotCapture(this);
        playerIdentity = new PlayerIdentity(this);
        worldRestore = new WorldRestore(this);
        genosReadModels = new GenosSnapshotReadModels(this);
        playerIntents = new PlayerIntentPipeline(this);
        adminPipeline = new AdminCommandExecutor(this);
        lifecycleQueries = new LifecycleQueries(this);
        familyQueries = new FamilyQueries(this);
        playerQueries = new PlayerQueries(this);
        householdLedgerQueries = new HouseholdLedgerQueries(this);
        housingQueries = new HousingQueries(this);
        economyQueries = new EconomyQueries(this);
        dayTimelineQueries = new DayTimelineQueries(this);
        mapBuildingReaders = new MapBuildingReaders(this);
        mapTerrainReaders = new MapTerrainReaders(this);

        // P1f: the social singletons are also the ones the HTTP endpoints resolve, so wiring the sink here is
        // what makes a friend request accepted over the API a fact in the store. A decision point given no tick
        // of its own (an unfriend, an unblock, a lift) stamps itself with the engine's current tick — read
        // unlocked, because `Now` is never called from a place that may take the world lock recursively.
        socialFacts.Tick = () => TickUnlocked;
        this.socialGraph.Facts = socialFacts;
        socialPrivacy?.Facts = socialFacts;
    }

    public bool IsRunning { get { using (ReadLock()) { return isRunning; } } }
    public World? World { get { using (ReadLock()) { return world; } } }
    public EconomyContext? Economy { get { using (ReadLock()) { return economy; } } }
    public SimulationClock Clock => clock;
    public SimulationClockOptions ClockOptions { get; set; } = new();
    /// <summary>
    /// The map this engine runs. Defaults to <see cref="Genelife.Map.MapOptions.Scaffold"/>
    /// — a small pre-creation placeholder — not the product default
    /// (<see cref="Genelife.Map.MapOptions.Default"/>), which a real world gets
    /// when it is created. See the Phase-4 note on generation cost at the product extent.
    /// </summary>
    public Genelife.Map.MapOptions MapOptions { get; set; } = Genelife.Map.MapOptions.Scaffold;
    /// <summary>
    /// Opt-in to building a world at the product extent (<see cref="Genelife.Map.MapOptions.Default"/>,
    /// 16,000²) or larger. Generating the whole tile plane once at creation made that extent minutes
    /// of CPU (PR #339), so <see cref="Initialize"/> hands this to
    /// <see cref="Genelife.Map.MapContext.Generate"/> and a world at the product extent without the
    /// opt-in is refused with a message that says what to do instead.
    /// <para>
    /// The API host sets it once, in <c>Program.cs</c>, next to the line that selects
    /// <see cref="Genelife.Map.MapOptions.Default"/>: every world that host builds — the start world, a
    /// world created by <c>POST /api/map/create</c>, and a restore — is a real world and is meant to be
    /// that size. A unit test leaves it <see langword="false"/> and runs on
    /// <see cref="Genelife.Map.MapOptions.Scaffold"/>; a <c>Scenario</c> test that means the product
    /// extent sets it explicitly.
    /// </para>
    /// </summary>
    public bool AllowProductExtent { get; set; }
    public Genelife.Map.MapGenerationOptions MapGenerationOptions { get; set; } = Genelife.Map.MapGenerationOptions.Default;
    public Genelife.Map.MovementOptions MovementOptions { get; set; } = Genelife.Map.MovementOptions.Default;
    public Genelife.Map.CommuteOptions CommuteOptions { get; set; } = Genelife.Map.CommuteOptions.Default;
    public MapContext? MapContext { get { using (ReadLock()) { return mapContext; } } }

    /// <summary>
    /// The tile plane handed to the next <see cref="Initialize"/> instead of generating one — the world's
    /// stored plane, decoded and verified by <c>MapPlaneCodec.Resolve</c> (P1,
    /// <c>docs/plans/event-sourced-world-state.md</c> §5). Set by <see cref="Restore"/> and consumed (and
    /// cleared) by the restore's own <see cref="Initialize"/>, so a creation still generates.
    /// </summary>
    private TileFlags[]? bootPlane;

    /// <summary>
    /// The <b>pointer</b> to this world's stored tile plane — the identity, encoding version, extent and
    /// payload digest a snapshot carries (schema 21). Null until the plane has been written (creation,
    /// after the ground changed) or read (a boot on a stored plane); the writer sets it by encoding the
    /// plane, so a capture never has to re-hash 256 million tiles to name the plane it points at.
    /// </summary>
    private MapPlaneReference? currentMapPlane;

    /// <summary>The plane pointer a capture writes, or null when this world has no stored plane yet.</summary>
    public MapPlaneReference? CurrentMapPlane { get { using (ReadLock()) { return currentMapPlane; } } }

    /// <summary>
    /// Encodes the live tile plane as the record to store (P1). Called when the ground is created or
    /// changes — a world creation, an accepted terrain edit (which bakes a chunk store internally) — never
    /// per capture. Returns null when no world is loaded.
    ///
    /// <para>
    /// It does <b>not</b> make the record this world's pointer: the caller writes the row and then calls
    /// <see cref="AttachMapPlane"/>, so a failed write leaves the previous pointer (and therefore every
    /// snapshot's reference) untouched instead of naming a plane that is not stored.
    /// </para>
    /// </summary>
    public MapPlaneRecord? CaptureMapPlane()
    {
        using (ReadLock())
        {
            if (mapContext is null)
                return null;

            return MapPlaneCodec.Encode(mapContext.Generated);
        }
    }

    /// <summary>
    /// Records the pointer of the plane that is now stored for this world, so every snapshot captured
    /// afterwards references that row (P1). Called after a successful write, never before one: a capture
    /// that names a plane nobody stored is a save that cannot boot.
    /// </summary>
    public void AttachMapPlane(MapPlaneReference reference)
    {
        using (WriteLock())
        {
            currentMapPlane = reference;
        }
    }

    public MovementIndex? MovementIndex { get { using (ReadLock()) { return movementIndex; } } }
    public IReadOnlyList<MapMetricsSnapshot> MapMetricsHistory => mapMetrics?.History ?? Array.Empty<MapMetricsSnapshot>();
    public int MapVersion { get { using (ReadLock()) { return mapContext?.Version ?? 0; } } }
    public int RandomSeed { get; set; } = 1;
    public EmploymentIndex? EmploymentIndex { get { using (ReadLock()) { return employmentIndex; } } }
    public RelationshipIndex Relationships { get { using (ReadLock()) { return relationshipIndex; } } }
    public RelationshipService? RelationshipService { get { using (ReadLock()) { return relationshipService; } } }
    public Genelife.Social.SocialGraphService SocialGraph => socialGraph;
    public Genelife.Family.PlayerRelationshipService? PlayerRelationships { get { using (ReadLock()) { return playerRelationships; } } }
    public Genelife.Social.VenueService? Venues { get { using (ReadLock()) { return venueService; } } }
    public Genelife.Social.VenueActivityService? VenueActivities { get { using (ReadLock()) { return venueActivities; } } }
    public RelationshipOptions RelationshipOptions { get { using (ReadLock()) { return relationshipOptions; } } }
    public RelationshipCache RelationshipCache { get { using (ReadLock()) { return relationshipCache; } } }
    public ReproductionOptions ReproductionOptions { get { using (ReadLock()) { return reproductionOptions; } } }
    public FamilyHousingPolicy FamilyHousingPolicy { get { using (ReadLock()) { return familyHousingPolicy; } } }
    public PregnancyIndex Pregnancies { get { using (ReadLock()) { return pregnancyIndex; } } }
    public PregnancyService? PregnancyService { get { using (ReadLock()) { return pregnancyService; } } }
    public InheritanceOptions InheritanceOptions { get { using (ReadLock()) { return inheritanceOptions; } } }
    public GuardianshipOptions GuardianshipOptions { get { using (ReadLock()) { return guardianshipOptions; } } }
    public TrustService? Trusts { get { using (ReadLock()) { return trustService; } } }
    public GuardianshipService? Guardianship { get { using (ReadLock()) { return guardianshipService; } } }
    public NetworkIdRegistry NetworkIds => networkIds;
    public PlayerRegistry Players => playerRegistry;
    public SnapshotHistory SnapshotHistory => history;
    public long LastSnapshotBuildTimeMs { get; private set; }
    public double LastTickMilliseconds { get; private set; }
    public long CurrentTick { get { using (ReadLock()) { return tick; } } }

    /// <summary>
    /// The tick a freshly created world starts at. The world clock measures the
    /// world's AGE, not the server's uptime: every new world begins here and never
    /// inherits the replaced world's tick (t_24c319ad). This is safe because nothing
    /// orders by the tick across worlds — the event store appends to per-event
    /// streams ordered by Marten's own sequence, and the snapshot journal is scoped
    /// to one world by <c>ISnapshotStore.Clear()</c>.
    /// </summary>
    public const long WorldEpoch = 0;

    /// <summary>
    /// The effective cadence (declared interval plus the registry's phase spread) of
    /// every registered system. Exposed so a perf harness can RECORD when each
    /// periodic pass runs and attribute a spike to a pass's cadence instead of
    /// discovering it from a trace.
    /// </summary>
    public IReadOnlyList<(string Name, Cadence Cadence)> SystemCadence
    {
        get
        {
            using (ReadLock())
            {
                return systems?.Schedule
                    ?? (IReadOnlyList<(string Name, Cadence Cadence)>)Array.Empty<(string, Cadence)>();
            }
        }
    }
    public bool SnapshotsEnabled { get; set; } = true;
    /// <summary>
    /// Phase-spreads the periodic systems across their interval so no single tick
    /// carries a whole month's (or pay cycle's) work. Must be set before
    /// <see cref="Initialize"/>. ON by default: the boundary pile-up is what produced
    /// the 50 ms-plus ticks and the dropped frames. Turning it off restores the legacy
    /// all-on-the-boundary schedule, for a measurement arm only.
    /// </summary>
    public bool StaggerCadence { get; set; } = true;
    /// <summary>
    /// When true the tick signals a dedicated consumer instead of building the
    /// snapshot inline. The hosted simulation loop enables this so snapshot
    /// construction stays off the tick budget. Tests that call Tick directly
    /// leave it false and get a synchronous snapshot.
    /// </summary>
    public bool AsyncSnapshots { get; set; }

    public void EnqueueCommand(EnqueuedCommand command)
    {
        queuedCommands.Enqueue(command);
    }

    public int QueuedCommandCount => queuedCommands.Count;

    /// <summary>
    /// Events collected by the tick loop for the persistence writer. The tick loop
    /// only enqueues them so document/event-store I/O never blocks the simulation.
    /// </summary>
    public ChannelReader<object> OutboundEvents => outboundEvents.Reader;

    public void Emit(object @event)
    {
        if (!outboundEvents.Writer.TryWrite(@event))
            Interlocked.Increment(ref droppedEventCount);
    }

    /// <summary>
    /// Discards the events queued for the persistence writer but not yet written, and returns how many.
    /// A world reset calls this after it has stopped the simulation: those events are facts of the world
    /// about to be dropped, and appending them to the re-created store would put one world's history on the
    /// next world's streams. The writer cannot tell them apart by generation once they are in the channel, so
    /// the reset empties the channel itself; a batch it has already dequeued is discarded by the write
    /// gate's generation check instead.
    /// </summary>
    public int DiscardQueuedEvents()
    {
        var discarded = 0;
        while (outboundEvents.Reader.TryRead(out _))
            discarded++;
        return discarded;
    }

    public long DroppedEventCount => Interlocked.Read(ref droppedEventCount);

    /// <summary>
    /// Feedback for intents that were admitted by the hub but rejected while the
    /// simulation applied them. The transport drains this queue and sends
    /// <c>IntentRejected</c> to the player's active connections.
    /// </summary>
    public bool TryDequeueIntentRejection(out IntentRejection rejection) =>
        intentRejections.TryDequeue(out rejection!);

    public int PendingIntentRejectionCount => intentRejections.Count;

    /// <summary>
    /// Real-time player death/respawn notices for the hub transport. Unlike the
    /// persisted event stream these are best-effort and scoped to one deployment.
    /// </summary>
    public bool TryDequeuePlayerLifecycleNotice(out PlayerLifecycleNotice notice) =>
        playerLifecycleNotices.TryDequeue(out notice!);

    /// <summary>
    /// Drains context-change notices for the action catalogue push (GDD chapter 08 §8.5(1)). The
    /// broadcast service builds the catalogue off the tick thread; enqueueing is O(1).
    /// </summary>
    public bool TryDequeueActionCatalogueNotice(out ActionCatalogueNotice notice) =>
        actionCatalogueNotices.TryDequeue(out notice!);

    private readonly ConcurrentQueue<ActionCatalogueNotice> actionCatalogueNotices = new();
    private readonly Dictionary<string, long> catalogueNoticeTicks = new(StringComparer.Ordinal);

    private void EnqueueActionCatalogueNotice(string playerId)
    {
        if (string.IsNullOrWhiteSpace(playerId))
            return;
        if (catalogueNoticeTicks.TryGetValue(playerId, out var last) && last == tick)
            return;

        catalogueNoticeTicks[playerId] = tick;
        if (catalogueNoticeTicks.Count > 8_192)
            catalogueNoticeTicks.Clear();

        actionCatalogueNotices.Enqueue(new ActionCatalogueNotice(playerId, tick));
    }

    private void RejectIntent(string playerId, long sequence, string code, string message)
    {
        if (string.IsNullOrWhiteSpace(playerId))
            return;

        intentRejections.Enqueue(new IntentRejection(playerId, sequence, code, message));
    }

    public void Initialize(
        EconomyOptions? economyOptions = null,
        HousingOptions? housingOptions = null,
        GeneticsOptions? geneticsOptions = null,
        RelationshipOptions? relationshipOptions = null,
        ReproductionOptions? reproductionOptions = null,
        FamilyHousingPolicy? familyHousingPolicy = null,
        InheritanceOptions? inheritanceOptions = null,
        GuardianshipOptions? guardianshipOptions = null,
        long startTick = WorldEpoch)
    {
        // Do not tear down a running engine's snapshot consumer just because a
        // second Initialize call arrives; the guarded block below returns early.
        if (IsRunning)
            return;

        if (!@lock.IsWriteLockHeld)
            StopSnapshotConsumer();

        using (WriteLock())
        {
            if (isRunning) return;
            world = World.Create();
            // P1: a restore who decoded the world's stored plane hands it here, so the world is built
            // from it instead of generating the same terrain again (265.5 s of a 3 m 59 s boot). Any
            // other Initialize — a creation — generates exactly as before. The plane is consumed, so a
            // later Initialize cannot silently reuse a stale one.
            var adoptedPlane = bootPlane;
            bootPlane = null;
            mapContext = adoptedPlane is null
                ? MapContext.Generate(world, MapOptions, MapGenerationOptions, AllowProductExtent)
                : MapContext.Adopt(world, MapOptions, MapGenerationOptions, adoptedPlane);
            movementIndex = new MovementIndex();
            mapMetrics = new MapMetricsSystem(world, mapContext.Map);
            emittedMapBuildings.Clear();
            emittedMapVersion = mapContext.Version;
            mapBuildingReaders.ClearRevisions();
            EmitMapGenerated(startTick);
            lastIntentSequence.Clear();
            metrics = new Metrics();
            genosReadModels.ClearAppearanceCache();
            genosReadModels.ClearPublishedPositions();
            Volatile.Write(ref cachedWorldData, null);
            worldDataPublishCounter = 0;
            employmentIndex = new EmploymentIndex();
            clock = new SimulationClock(ClockOptions);
            economy = new EconomyContext(
                world,
                employmentIndex,
                options: economyOptions,
                clock: clock,
                randomSeed: RandomSeed,
                housingOptions: housingOptions,
                geneticsOptions: geneticsOptions);
            economy.Housing.AttachNetworkIdAllocator(entity => networkIds.Allocate(entity));
            economy.Life.AttachNetworkIdAllocator(entity => networkIds.Allocate(entity));

            this.relationshipOptions = relationshipOptions ?? RelationshipOptions.Default;
            this.relationshipOptions.Validate();
            relationshipIndex = new RelationshipIndex();
            relationshipCache = new RelationshipCache();
            relationshipIndex.NetworkIdResolver = entity =>
                world.Has<NetworkId>(entity) ? world.Get<NetworkId>(entity).Value : (ulong)entity.Id;
            relationshipService = new RelationshipService(world, relationshipIndex)
            {
                NetworkIdAllocator = entity => networkIds.Allocate(entity),
                NetworkIdRemover = entity => networkIds.Remove(entity),
                EdgeCreated = (edge, relationship) => economy?.Emit(new RelationshipFormed(
                    GetNetworkId(world, edge),
                    GetNetworkId(world, relationship.From),
                    GetNetworkId(world, relationship.To),
                    relationship.Kind.ToString(),
                    relationship.Source.ToString(),
                    relationship.SinceTick)),
                EdgeChanged = (edge, relationship) => economy?.Emit(new RelationshipFormed(
                    GetNetworkId(world, edge),
                    GetNetworkId(world, relationship.From),
                    GetNetworkId(world, relationship.To),
                    relationship.Kind.ToString(),
                    relationship.Source.ToString(),
                    relationship.SinceTick)),
                EdgeRemoved = (edge, relationship) =>
                {
                    var edgeId = GetNetworkId(world, edge);
                    var fromId = GetNetworkId(world, relationship.From);
                    var toId = GetNetworkId(world, relationship.To);
                    if (edgeId == 0 || fromId == 0 || toId == 0)
                        return;
                    economy?.Emit(new RelationshipEnded(
                        edgeId, fromId, toId, relationship.Kind.ToString(), tick));
                }
            };

            this.reproductionOptions = reproductionOptions ?? ReproductionOptions.Default;
            this.reproductionOptions.Validate();
            this.familyHousingPolicy = familyHousingPolicy ?? FamilyHousingPolicy.Default;
            this.familyHousingPolicy.Validate();
            pregnancyIndex = new PregnancyIndex();
            pregnancyIndex.AttachWorld(world);
            pregnancyService = new PregnancyService(world, pregnancyIndex)
            {
                NetworkIdAllocator = entity => networkIds.Allocate(entity),
                NetworkIdRemover = entity => networkIds.Remove(entity)
            };
            newbornFactory = new NewbornFactory(
                world,
                economy,
                relationshipService,
                entity => networkIds.Allocate(entity));
            this.inheritanceOptions = inheritanceOptions ?? InheritanceOptions.Default;
            this.inheritanceOptions.Validate();
            this.guardianshipOptions = guardianshipOptions ?? GuardianshipOptions.Default;
            this.guardianshipOptions.Validate();
            trustService = new TrustService(world, economy, relationshipIndex)
            {
                NetworkIdAllocator = entity => networkIds.Allocate(entity),
                NetworkIdRemover = entity => networkIds.Remove(entity)
            };
            guardianshipService = new GuardianshipService(
                world,
                economy,
                relationshipIndex,
                relationshipService!,
                this.guardianshipOptions);

            playerRegistry.Clear();
            playerCommandResults.Clear();
            playerCommandAudit.Clear();
            pendingPlayerCommands.Clear();
            disconnectedPlayers.Clear();
            connectedPlayers.Clear();
            playerRelationships = new Genelife.Family.PlayerRelationshipService(
                world,
                economy,
                playerRegistry,
                relationshipIndex,
                relationshipService!,
                socialGraph,
                this.relationshipOptions);
            venueService = new Genelife.Social.VenueService(
                world,
                playerRegistry,
                economy,
                venueOptions,
                connections is null ? null : playerId => connections.GetConnections(playerId).Count > 0);
            venueActivities = new Genelife.Social.VenueActivityService(
                world,
                economy,
                playerRegistry,
                venueService,
                socialGraph);
            playerActions = new PlayerActionService(
                world,
                economy,
                networkIds,
                playerRegistry,
                relationshipIndex,
                relationshipService!,
                pregnancyIndex,
                pregnancyService!,
                this.relationshipOptions,
                this.reproductionOptions,
                playerRelationships,
                venueService,
                venueActivities,
                mapContext.Map,
                movementIndex,
                () => mapContext.Version);

            systems = new SystemRegistry(
                samplingInterval: 5,
                spreadPeriodicCadence: StaggerCadence,
                spreadMinInterval: clock.TicksPerMonth);
            // Presence first: it derives the per-entity Absent marker from the
            // connected-player registry, and NeedsDecay/Decision below read it.
            systems.Register(new PlayerPresenceSystem(world, connectedPlayers));
            systems.Register(new NeedsDecaySystem(world));
            systems.Register(new PathfindingSystem(
                world,
                mapContext.Map,
                movementIndex,
                MovementOptions.PathRequestBudgetPerTick,
                MovementOptions.MaxPathIterationsPerTick,
                (entity, _) => OnPlayerRouteFailed(entity)));
            systems.Register(new MovementSystem(world, mapContext.Map, movementIndex, MovementOptions.PlayerSpeedTilesPerSecond));
            systems.Register(new VenuePresenceSystem(venueService));
            systems.Register(mapMetrics);
            systems.Register(new HousingModifierSystem(world, economy.Housing));
            systems.Register(new AgingSystem(world, economy));
            systems.Register(new HealthSystem(world, economy));
            systems.Register(new DecisionSystem(world));
            systems.Register(new ActionLedgerSystem(world, actionLedgers));
            systems.Register(new ActionSystem(world));
            systems.Register(new EducationSystem(world, economy));
            systems.Register(new EnrollmentSystem(world, economy));
            systems.Register(new WorkScheduleSystem(world, economy, mapContext, movementIndex, CommuteOptions));
            systems.Register(new AttendanceSystem(world, economy));
            systems.Register(new CareerSystem(world, economy));
            systems.Register(new ConceptionSystem(world, economy, relationshipIndex, pregnancyIndex, pregnancyService, this.reproductionOptions));
            systems.Register(new PregnancySystem(world, economy, pregnancyIndex, pregnancyService, this.reproductionOptions));
            systems.Register(new BirthSystem(world, economy, pregnancyIndex, pregnancyService, newbornFactory, entity => networkIds.Allocate(entity), this.reproductionOptions));
            systems.Register(new FamilyHouseholdSystem(world, economy, relationshipIndex, this.relationshipOptions, this.familyHousingPolicy));
            systems.Register(new TrustSystem(economy, trustService));
            systems.Register(new StateCareSystem(world, economy));
            systems.Register(new RelationshipExposureSystem(world, economy, relationshipIndex, this.relationshipOptions, relationshipCache, mapContext.Options));
            systems.Register(new AttractionSystem(world, economy, relationshipIndex, this.relationshipOptions, relationshipCache));
            systems.Register(new PairingSystem(world, economy, relationshipService!, relationshipIndex, this.relationshipOptions, relationshipCache));
            systems.Register(new StageProgressionSystem(world, economy));
            systems.Register(new HiringSystem(world, employmentIndex, 25, economy));
            systems.Register(new PensionSystem(world, economy));
            systems.Register(new UnemploymentBenefitSystem(world, economy));
            systems.Register(new ElderDeclineSystem(world, economy));
            systems.Register(new MortalitySystem(world, economy));
            systems.Register(new NeedsDeathSystem(world, economy));
            systems.Register(new DeathProcessingSystem(
                world,
                economy,
                relationships: relationshipService,
                relationshipIndex: relationshipIndex,
                guardianship: guardianshipService,
                inheritanceOptions: this.inheritanceOptions,
                trusts: trustService,
                pregnancies: pregnancyService));
            systems.Register(new EstateSettlementSystem(
                world,
                economy,
                relationshipIndex: relationshipIndex,
                relationshipService: relationshipService,
                inheritanceOptions: this.inheritanceOptions,
                trusts: trustService));
            systems.Register(new PopulationInflowSystem(world, economy, mapContext));
            systems.Register(new PopulationMetricsSystem(world, economy, relationships: relationshipIndex));
            systems.Register(new CompanyRevenueSystem(world, economy));
            systems.Register(new ConsumerSpendingSystem(world, economy));
            systems.Register(new PayrollSystem(world, economy));
            systems.Register(new CompanyCostsSystem(world, economy));
            systems.Register(new RentSystem(world, economy));
            systems.Register(new HousingMoveSystem(world, economy));
            systems.Register(new HousingMarketSystem(world, economy));
            systems.Register(new MaintenanceSystem(world, economy));
            systems.Register(new EvictionSystem(world, economy));
            systems.Register(new BasicIncomeSystem(world, economy));
            systems.Register(new BankingSystem(world, economy));
            systems.Register(new CorporateTaxSystem(world, economy));
            systems.Register(new CreditSystem(world, economy));
            systems.Register(new CompanySolvencySystem(world, economy));
            systems.Register(new JobGrowthSystem(world, networkIds, economy, employmentIndex, mapContext));
            systems.Register(new JobSeekerSystem(world, 100, economy));
            systems.Register(new HousingDevelopmentSystem(world, economy, mapContext));
            systems.Register(new WealthWindowSystem(world, economy));
            systems.Register(new EconomyMetricsSystem(world, economy));
            systems.Register(new HousingMetricsSystem(world, economy));
            systems.Register(new UtilityConsumptionSystem(
                world,
                economy,
                entity => networkIds.AllocateInfrastructure(entity)));
            systems.Register(new UtilityOutageSystem(world, economy));
            systems.Register(new GroceryStockSystem(
                world,
                economy,
                entity => networkIds.AllocateInfrastructure(entity)));
            // Pinned to the boundary tick: the player-lifecycle pass must inspect a dead
            // genos BEFORE the every-tick DeathProcessing destroys it. Moving the pass
            // off the boundary (the periodic phase spread) loses that race.
            systems.Register(new PlayerLifecycleSystem(
                world,
                economy,
                playerRegistry,
                relationshipIndex,
                this.inheritanceOptions,
                CreateContinuationGenos), spread: false);
            systems.Register(new PlayerEmploymentSystem(world, economy));
            systems.Register(new PlayerHouseholdSystem(world, economy));
            systems.Register(new PlayerConsumptionSystem(world, economy));
            systems.Register(new PlayerLifeMetricsSystem(world, economy, playerRegistry));
            systems.Register(new NutritionSystem(world, economy));
            systems.Register(new ConsumptionMetricsSystem(world, economy));

            networkIds.Clear();
            history.Clear();
            tick = startTick;
            isRunning = true;
        }
    }

    public void Shutdown()
    {
        // A capture that is mid-flight belongs to a world that is about to disappear:
        // release the waiting save now, before taking the lock, so it does not hang.
        AbandonSnapshot();

        if (!@lock.IsWriteLockHeld)
            StopSnapshotConsumer();

        IWorldSaveBatch? batchToSave = null;

        using (WriteLock())
        {
            if (!isRunning)
                return;

            if (world != null && employmentIndex != null && worldPersistence != null)
                batchToSave = worldPersistence.Build(world, employmentIndex);

            metrics.Flush();
            world?.Dispose();
            world = null;
            economy = null;
            mapContext = null;
            movementIndex = null;
            mapMetrics = null;
            employmentIndex = null;
            relationshipService = null;
            relationshipCache.Clear();
            relationshipIndex.Clear();
            pregnancyService = null;
            pregnancyIndex.Clear();
            newbornFactory = null;
            trustService = null;
            guardianshipService = null;
            playerActions = null;
            playerRegistry.Clear();
            playerCommandResults.Clear();
            playerCommandAudit.Clear();
            pendingPlayerCommands.Clear();
            disconnectedPlayers.Clear();
            connectedPlayers.Clear();
            systems = null;
            history.Clear();
            scheduleLog.Clear();
            actionLedgers.Clear();
            networkIds.Clear();
            mapBuildingReaders.ClearRevisions();
            _latest = null;
            genosReadModels.ClearPublishedPositions();
            Volatile.Write(ref cachedWorldData, null);
            genosReadModels.ClearAppearanceCache();
            isRunning = false;
        }

        if (batchToSave != null && worldPersistence != null)
        {
            try
            {
                worldPersistence.SaveBatchAsync(batchToSave).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                // Shutdown must never fail because the document store is
                // unavailable. The world is already torn down; the only loss is the
                // last few seconds of document state, which the periodic save bounds.
                // Without this, a down store crash-looped the host at startup.
                logger?.LogWarning(ex, "World save during shutdown failed; discarding (world already stopped)");
            }
        }
    }

    /// <summary>
    /// Captures a consistent world save batch under the simulation lock. The caller
    /// persists it off the tick thread.
    /// </summary>
    public IWorldSaveBatch? PrepareSave()
    {
        using (ReadLock())
        {
            if (!isRunning || world == null || employmentIndex == null || worldPersistence == null)
                return null;

            return worldPersistence.Build(world, employmentIndex);
        }
    }

    public void Tick(float deltaTime)
    {
        // A world that is not running yet (boot restore in flight) has nothing to tick.
        // Queueing for the write lock there made the loop wait out the whole restore and
        // then report it as a ~40 s "tick overrun" plus hundreds of dropped catch-up ticks
        // for a world that did not exist yet. Clear the last measurement too: the loop
        // re-reads it every tick, and a stale value is logged as an overrun for ever.
        if (!Volatile.Read(ref isRunning) || restoring)
        {
            LastTickMilliseconds = 0;
            return;
        }

        var events = tickEvents;
        events.Clear();

        DrainCommands();
        DrainAdminCommands();
        DrainPlayerIntents();

        var tickStart = Stopwatch.GetTimestamp();
        var allocatedStart = GC.GetAllocatedBytesForCurrentThread();
        var hasEventConsumer = eventConsumerProbe?.HasConsumer == true;

        // Phase 1: mutate the world under the write lock only.
        World currentWorld;
        using (WriteLock())
        {
            if (!isRunning || world == null)
                return;

            tick++;
            currentWorld = world;

            var context = new SimulationContext(tick, deltaTime, clock);
            economy.Tick = tick;

            if (systems != null)
                systems.Update(in context, recordSystemRun);

            if (economy is not null)
            {
                foreach (var e in economy.DrainEvents())
                {
                    events.Add(e);
                    // GLF-66: the payslip window is a projection over the SAME document the
                    // persistence writer appends. One writer (this drain), one source (WagesPaid),
                    // so the archive cannot hold a payslip the event did not state.
                    if (e is WagesPaid wagesPaid)
                        economy.Payslips.Record(wagesPaid);
                    // Tap the same outbound stream the persistence writer drains, for the day
                    // ribbon's recorded lane. Cheap: only the classified kinds are retained.
                    scheduleLog.Observe(e, tick);
                    ObservePlayerLifecycleEvent(currentWorld, e, events);
                }
            }

            // P1f: the social graph's facts, taken here rather than appended where they were decided. A social
            // decision is made on a request thread between ticks, and this is the one thread that writes the
            // outbound channel.
            DrainSocialFacts(events);
        }

        // Phase 2: read the world under the read lock. Snapshot construction and
        // event collection no longer block request readers behind the write lock.
        using (ReadLock())
        {
            // Collecting map events is a full-world pass that only the persistence
            // writer consumes. Skip it entirely when nobody reads the outbound channel.
            //
            // Genos needs are deliberately NOT collected here. Per-tick needs are
            // derived state the simulation recomputes every tick; event-sourcing them
            // wrote ~1,500 rows/second into mt_events - 97% of the whole store
            // (t_e2564c46) - and inlined them onto GenosDocument, which the periodic
            // world save already writes straight from the live world. The read model's
            // needs columns are refreshed by WorldSaveService.Build every 30 s, and the
            // browser client reads needs from the world snapshot, not from an event.
            if (hasEventConsumer)
            {
                CollectMapEvents(events);

                // P1b: every 600 ticks the volatile values are written as STATE instead of as a
                // per-tick change log - the same cadence as the world snapshot, so a document is
                // current to within 600 ticks (docs/plans/event-sourced-world-state.md §3.1, §3.3).
                if (tick % SimulationCheckpoint.IntervalTicks == 0)
                    CollectCheckpoint(currentWorld, events);
            }

            if (SnapshotsEnabled)
            {
                if (AsyncSnapshots)
                {
                    SignalSnapshotConsumer();
                }
                else
                {
                    PublishSnapshot(currentWorld);
                }
            }
        }

        // A periodic save that was requested by the timer advances one bounded slice per
        // tick, on this thread and under the world lock for the slice only. It is counted
        // in the tick budget below: if a slice ever grew into an overrun, that would be
        // visible rather than hidden.
        AdvanceSnapshotCapture();

        var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedStart;
        LastTickMilliseconds = ElapsedMilliseconds(tickStart);
        metrics.RecordTick(LastTickMilliseconds, allocatedBytes, currentWorld.Size);

        if (hasEventConsumer)
            events.Add(new TickCompleted(tick, currentWorld.Size, ElapsedMilliseconds(tickStart)));

        if (hasEventConsumer)
        {
            foreach (var e in events)
            {
                if (!outboundEvents.Writer.TryWrite(e))
                    Interlocked.Increment(ref droppedEventCount);
            }
        }
    }

    /// <summary>
    /// Entities materialised per tick while a periodic save is capturing. Small enough
    /// that one slice stays far inside the tick budget, large enough that an 11k-entity
    /// world is captured in a couple of seconds.
    /// </summary>
    public const int DefaultSnapshotSliceEntities = 256;

    /// <summary>
    /// Asks the tick thread to capture a snapshot. Returns a task that completes with the
    /// finished snapshot, or <c>null</c> when a capture is already pending or running — the
    /// caller must not queue: a save that is behind is skipped and recorded.
    /// </summary>
    public Task<WorldSaveSnapshot?>? TryRequestWorldSave(NetworkIdRegistry networkIds) =>
        snapshotCapture.TryRequestWorldSave(networkIds);

    /// <summary>
    /// Drops a pending or in-flight capture (simulation stopping). The waiting caller
    /// receives <c>null</c> and does not write anything.
    /// </summary>
    public void AbandonSnapshot() => snapshotCapture.AbandonSnapshot();

    /// <summary>Entities materialised per tick by the periodic save.</summary>
    public int SnapshotSliceEntities
    {
        get => snapshotCapture.SnapshotSliceEntities;
        set => snapshotCapture.SnapshotSliceEntities = value;
    }

    /// <summary>
    /// Saves the periodic timer asked for but could not start because the previous one
    /// was still capturing or writing. Recorded rather than queued: a save that cannot
    /// keep up is visible, not silently piled up behind the tick.
    /// </summary>
    public long SkippedSnapshots => snapshotCapture.SkippedSnapshots;

    /// <summary>
    /// Runs one bounded slice of the requested capture. Called by the tick thread at the
    /// end of every tick, so the world lock is taken for a slice and never for the whole
    /// world. No-op when nothing was requested.
    /// </summary>
    private void AdvanceSnapshotCapture()
    {
        // Hot path: a tick with no capture pending must not take a lock at all.
        if (!snapshotCapture.HasWork)
            return;

        var capture = snapshotCapture.BeginSlice(world!, worldPersistence, employmentIndex);
        if (capture is null)
            return;

        var sliceStart = Stopwatch.GetTimestamp();
        bool finished;
        try
        {
            using (WriteLock())
            {
                finished = capture.Step();
            }
        }
        catch (Exception ex)
        {
            snapshotCapture.Fail(ex);
            return;
        }

        capture.RecordSliceMilliseconds(Stopwatch.GetElapsedTime(sliceStart).TotalMilliseconds);
        snapshotCapture.CompleteSlice(capture, finished);
    }

    /// <summary>
    /// Builds and publishes a world snapshot. The caller must hold at least the
    /// read lock so the world cannot change underneath the enumeration.
    /// </summary>
    private void PublishSnapshot(World currentWorld)
    {
        var snapshotStart = Stopwatch.GetTimestamp();
        var genoses = genosReadModels.BuildGenosSnapshots(currentWorld);
        var companies = GenosSnapshotReadModels.BuildCompanySnapshots(currentWorld, employmentIndex!);
        var next = new WorldSnapshot(tick, WorldSnapshot.CurrentVersion, genoses, companies);
        LastSnapshotBuildTimeMs = (long)ElapsedMilliseconds(snapshotStart);

        Interlocked.Exchange(ref _latest, next);
        history.Record(next);

        // Publish the draw read with the same tick the rest of the snapshot was read at.
        // A failure here must not break the snapshot: clear the published copy so the
        // endpoint falls back to the locked scan and fails loudly there (t_9ee2f1ba).
        try
        {
            genosReadModels.PublishPositions(currentWorld, next.Tick);
        }
        catch (InvalidOperationException)
        {
            genosReadModels.ClearPublishedPositions();
        }

        metrics.RecordSystem("SnapshotBuild", LastSnapshotBuildTimeMs, 0);
    }

    private void SignalSnapshotConsumer()
    {
        EnsureSnapshotConsumer();
        var signal = snapshotSignal;
        if (signal is not null && Interlocked.Exchange(ref snapshotPending, 1) == 0)
            signal.Set();
    }

    private void EnsureSnapshotConsumer()
    {
        lock (snapshotConsumerGate)
        {
            if (snapshotThread is not null)
                return;

            var cancellation = new CancellationTokenSource();
            var signal = new AutoResetEvent(false);
            snapshotCancellation = cancellation;
            snapshotSignal = signal;

            // Capture the locals in the thread body, never the mutable fields: a
            // concurrent StopSnapshotConsumer nulls the fields, so reading
            // snapshotCancellation inside the lambda threw NullReferenceException
            // on the consumer thread.
            var thread = new Thread(() => SnapshotConsumerLoop(signal, cancellation.Token))
            {
                IsBackground = true,
                Name = "genelife-snapshot-consumer"
            };
            snapshotThread = thread;

            // Start while holding the gate so StopSnapshotConsumer can never
            // observe a published-but-unstarted thread and Join it.
            thread.Start();
        }
    }

    /// <summary>
    /// Builds the world snapshot off the tick thread. Signals are coalesced: if
    /// the tick publishes several times while a build is in flight, the consumer
    /// builds the latest world once and moves on.
    /// </summary>
    private void SnapshotConsumerLoop(AutoResetEvent signal, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                signal.WaitOne(100);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (cancellationToken.IsCancellationRequested)
                return;

            if (Interlocked.Exchange(ref snapshotPending, 0) == 0)
                continue;

            try
            {
                using (ReadLock())
                {
                    if (!isRunning || world is null || !SnapshotsEnabled)
                        continue;

                    PublishSnapshot(world);

                    // Refresh the /api/data read model here — off the tick thread, under the
                    // read lock we already hold — so a request serves the copy instead of
                    // scanning the world behind the tick's exclusive lock (t_7a31c312).
                    if (++worldDataPublishCounter >= WorldDataPublishIntervalTicks)
                    {
                        worldDataPublishCounter = 0;
                        Volatile.Write(ref cachedWorldData, BuildWorldData());
                    }
                }
            }
            catch (Exception)
            {
                // Snapshot construction must never take down the consumer; the
                // next tick will publish again.
            }
        }
    }

    private void StopSnapshotConsumer()
    {
        Thread? thread;
        AutoResetEvent? signal;
        CancellationTokenSource? cancellation;

        // Detach the consumer under the same gate EnsureSnapshotConsumer uses, so
        // only one caller ever owns a given consumer and the thread it hands back
        // is always started.
        lock (snapshotConsumerGate)
        {
            cancellation = snapshotCancellation;
            signal = snapshotSignal;
            thread = snapshotThread;

            snapshotCancellation = null;
            snapshotSignal = null;
            snapshotThread = null;
        }

        if (cancellation is null || thread is null)
            return;

        cancellation.Cancel();
        try
        {
            signal?.Set();
        }
        catch (ObjectDisposedException)
        {
        }

        if (thread != Thread.CurrentThread)
            thread.Join(TimeSpan.FromSeconds(5));

        signal?.Dispose();
        cancellation.Dispose();
        Interlocked.Exchange(ref snapshotPending, 0);
    }

    private void ObservePlayerLifecycleEvent(World currentWorld, object @event, List<object> events)
    {
        switch (@event)
        {
            case PlayerMoved moved:
                EnqueueActionCatalogueNotice(moved.PlayerId);
                return;
            case PlayerLeaseStarted lease:
                EnqueueActionCatalogueNotice(lease.PlayerId);
                return;
            case PlayerHired hired:
                EnqueueActionCatalogueNotice(hired.PlayerId);
                return;
            case PlayerQuitJob quit:
                EnqueueActionCatalogueNotice(quit.PlayerId);
                return;
        }

        if (@event is GenosDied died &&
            networkIds.TryGetEntity(new NetworkId(died.GenosNetworkId), out var dead) &&
            currentWorld.IsAlive(dead))
        {
            PlayerProfile? profile = null;
            if (playerRegistry.TryGetByGenos(dead, out var byGenos))
                profile = byGenos;
            else if (playerRegistry.TryGetByLastGenosNetworkId(died.GenosNetworkId, out var byLast))
                profile = byLast;

            if (profile is not null)
            {
                profile.LastGenosName ??= died.Name;
                profile.LastGenosAge = profile.LastGenosAge == 0 ? died.Age : profile.LastGenosAge;
                if (profile.LastGenosTraits is null && currentWorld.Has<Traits>(dead))
                    profile.LastGenosTraits = currentWorld.Get<Traits>(dead);
                if (profile.LastGenosHouseholdNetworkId == 0)
                    profile.LastGenosHouseholdNetworkId = died.HouseholdNetworkId;
                if (profile.LastGenosDeathTick == 0)
                    profile.LastGenosDeathTick = died.Tick;
            }

            return;
        }

        if (@event is PlayerAwaitingContinuation awaiting)
        {
            if (awaiting.CanRespawn &&
                playerRegistry.TryGet(awaiting.PlayerId, out var profile))
            {
                profile.LastGenosName ??= awaiting.Name;
                profile.LastGenosAge = profile.LastGenosAge == 0 ? awaiting.Age : profile.LastGenosAge;

                // The monthly estate pass removes the dead genos's relationship
                // edges. Create the respawn child after that pass but while the
                // dead entity still exists so the parent edge survives.
                if (profile.ContinuationPolicy == PlayerContinuationPolicy.Respawn &&
                    profile.PendingRespawnGenosNetworkId == 0 &&
                    networkIds.TryGetEntity(new NetworkId(awaiting.GenosNetworkId), out var deadEntity) &&
                    currentWorld.IsAlive(deadEntity) &&
                    currentWorld.Has<Dead>(deadEntity))
                {
                    TryCreatePendingRespawnChild(
                        currentWorld,
                        profile,
                        deadEntity,
                        awaiting.GenosNetworkId,
                        profile.LastGenosHouseholdNetworkId,
                        awaiting.Tick,
                        events);
                }
            }

            playerLifecycleNotices.Enqueue(new PlayerLifecycleNotice(
                awaiting.PlayerId,
                "died",
                awaiting.GenosNetworkId,
                0,
                awaiting.Name,
                awaiting.Age,
                awaiting.Cause,
                awaiting.Tick,
                awaiting.CanRespawn));
            return;
        }

        if (@event is PlayerContinuationApplied applied)
        {
            playerLifecycleNotices.Enqueue(new PlayerLifecycleNotice(
                applied.PlayerId,
                "respawned",
                applied.NewGenosNetworkId,
                applied.PreviousGenosNetworkId,
                applied.Name,
                0,
                null,
                applied.Tick,
                false));
        }
    }

    /// <summary>
    /// For a Respawn-policy player, create the child immediately at death. The
    /// dead entity is still alive here, which is the only reliable window for
    /// linking the parent edge; the player later takes control of this genos.
    /// </summary>
    private void TryCreatePendingRespawnChild(
        World currentWorld,
        PlayerProfile profile,
        Entity dead,
        ulong genosNetworkId,
        ulong householdNetworkId,
        long tick,
        List<object> events)
    {
        if (profile.ContinuationPolicy != PlayerContinuationPolicy.Respawn ||
            profile.Observer ||
            profile.PendingRespawnGenosNetworkId != 0 ||
            newbornFactory is null ||
            economy is null)
        {
            return;
        }

        var household = Entity.Null;
        if (householdNetworkId != 0 &&
            networkIds.TryGetEntity(new NetworkId(householdNetworkId), out var householdEntity) &&
            currentWorld.IsAlive(householdEntity) &&
            economy.Housing.MemberCount(householdEntity) > 0)
        {
            household = householdEntity;
        }

        var parentTraits = profile.LastGenosTraits;
        if (parentTraits is null && currentWorld.Has<Traits>(dead))
            parentTraits = currentWorld.Get<Traits>(dead);

        var age = economy.Life.Policy.WorkStartAge;
        var child = newbornFactory.CreateChild(dead, parentTraits, household, age, tick);
        var childNetworkId = currentWorld.Has<NetworkId>(child.Entity)
            ? currentWorld.Get<NetworkId>(child.Entity).Value
            : 0;

        if (mapContext is not null)
            PlayerSpawnService.PlaceAt(currentWorld, child.Entity, economy.Housing, mapContext, childNetworkId);
        if (!currentWorld.Has<MovementState>(child.Entity))
            currentWorld.Add(child.Entity, new MovementState(MovementOptions.PlayerSpeedTilesPerSecond));

        profile.PendingRespawnGenosNetworkId = childNetworkId;
        // P1n: the child's two facts describe the child (its parents, its household, its name); what a load needs is the
        // PLAYER's pointer at it, which is a different owner — a child born to a pregnancy emits the same two facts.
        events.Add(new PlayerRespawnChildCreated(
            profile.PlayerId,
            genosNetworkId,
            childNetworkId,
            tick));
        events.Add(new ChildBorn(
            childNetworkId,
            genosNetworkId,
            0,
            householdNetworkId,
            tick));
        events.Add(new BirthRecorded(childNetworkId, 0, child.Name, tick));
    }

    /// <summary>
    /// Emits the 600-tick checkpoint (P1b, <c>docs/plans/event-sourced-world-state.md</c> §3.1):
    /// <c>Needs</c>, the current action and its remaining time, world position, tile and sub-tile
    /// position, and the move state, for every genos that has them.
    ///
    /// <para>
    /// One event per <see cref="SimulationCheckpoint.BatchSize"/> entities, so a 5 000-genos world
    /// writes 3 events rather than 5 000 rows: the bytes are the same, the row count is not.
    /// </para>
    ///
    /// <para>
    /// The entity predicate is deliberately the one <c>WorldSnapshotCapture.CaptureGenos</c> uses, so
    /// the checkpoint covers exactly the set the snapshot calls a genos. The caller holds the read lock.
    /// </para>
    /// </summary>
    private void CollectCheckpoint(World currentWorld, List<object> events)
    {
        var entries = new List<GenosCheckpoint>(currentWorld.Size);
        var query = new QueryDescription().WithAll<NetworkId, GenName, Needs, Alive>();
        currentWorld.Query(in query, (Entity entity, ref NetworkId networkId, ref Needs needs) =>
        {
            var action = currentWorld.Has<CurrentAction>(entity)
                ? currentWorld.Get<CurrentAction>(entity)
                : new CurrentAction(ActionType.Idle, 0f);

            var x = 0f;
            var y = 0f;
            if (currentWorld.Has<Location>(entity))
            {
                var location = currentWorld.Get<Location>(entity);
                x = location.Position.X;
                y = location.Position.Y;
            }

            var hasTile = currentWorld.Has<TilePosition>(entity);
            var tileX = 0;
            var tileY = 0;
            if (hasTile)
            {
                var tile = currentWorld.Get<TilePosition>(entity).Tile;
                tileX = tile.X;
                tileY = tile.Y;
            }

            var hasTarget = currentWorld.Has<MoveTarget>(entity) && currentWorld.Get<MoveTarget>(entity).HasTarget;
            var targetX = 0;
            var targetY = 0;
            if (hasTarget)
            {
                var target = currentWorld.Get<MoveTarget>(entity).Tile;
                targetX = target.X;
                targetY = target.Y;
            }

            var fromX = 0;
            var fromY = 0;
            var toX = 0;
            var toY = 0;
            var progress = 0f;
            var isMoving = false;
            var subTileX = 0f;
            var subTileY = 0f;
            if (currentWorld.Has<MovementState>(entity))
            {
                var movement = currentWorld.Get<MovementState>(entity);
                fromX = movement.From.X;
                fromY = movement.From.Y;
                toX = movement.To.X;
                toY = movement.To.Y;
                progress = movement.Progress;
                isMoving = movement.IsMoving;
                // The sub-tile position is the interpolated point between the two tiles: what the
                // entity actually stands on, which neither Location nor TilePosition alone says.
                subTileX = movement.IsMoving
                    ? movement.From.X + (movement.To.X - movement.From.X) * movement.Progress
                    : 0f;
                subTileY = movement.IsMoving
                    ? movement.From.Y + (movement.To.Y - movement.From.Y) * movement.Progress
                    : 0f;
            }

            // The open shift (P1c): ShiftStarted/ShiftEnded are never persisted, so the checkpoint is the
            // only carrier of WorkSchedule's live state and of the wage day that keeps GLF-67's one-wage-
            // per-day rule from paying twice across a restart.
            var isAtWork = false;
            var shiftTicksRemaining = 0;
            var lastShiftStartTick = 0L;
            var lastShiftEndTick = 0L;
            if (currentWorld.Has<WorkSchedule>(entity))
            {
                var schedule = currentWorld.Get<WorkSchedule>(entity);
                isAtWork = schedule.IsAtWork;
                shiftTicksRemaining = schedule.ShiftTicksRemaining;
                lastShiftStartTick = schedule.LastShiftStartTick;
                lastShiftEndTick = schedule.LastShiftEndTick;
            }

            var wagePaidDay = currentWorld.Has<WageDay>(entity)
                ? currentWorld.Get<WageDay>(entity).LastPaidDay
                : 0L;

            entries.Add(new GenosCheckpoint(
                networkId.Value,
                needs.Hunger,
                needs.Energy,
                needs.Hygiene,
                needs.Bladder,
                action.Type.ToString(),
                action.TimeRemaining,
                x,
                y,
                hasTile,
                tileX,
                tileY,
                subTileX,
                subTileY,
                hasTarget,
                targetX,
                targetY,
                fromX,
                fromY,
                toX,
                toY,
                progress,
                isMoving,
                isAtWork,
                shiftTicksRemaining,
                lastShiftStartTick,
                lastShiftEndTick,
                wagePaidDay));
        });

        if (entries.Count == 0)
            return;

        var batchCount = (entries.Count + SimulationCheckpoint.BatchSize - 1) / SimulationCheckpoint.BatchSize;
        for (var index = 0; index < batchCount; index++)
        {
            var offset = index * SimulationCheckpoint.BatchSize;
            var size = Math.Min(SimulationCheckpoint.BatchSize, entries.Count - offset);
            events.Add(new WorldCheckpoint(tick, index, batchCount, entries.GetRange(offset, size)));
        }
    }

    private void CollectMapEvents(List<object> events)
    {
        if (mapContext is null || mapContext.Version == emittedMapVersion)
            return;

        var mapId = mapContext.Options.MapId;
        var current = mapContext.Map.Placements;
        foreach (var pair in current.OrderBy(pair => pair.Key.Value))
        {
            var placed = BuildPlacedEvent(pair.Key, pair.Value, tick);
            if (!emittedMapBuildings.TryGetValue(pair.Key.Value, out var previous) || !MapEventsEqual(previous, placed))
                events.Add(placed);
            emittedMapBuildings[pair.Key.Value] = placed;
        }

        foreach (var previous in emittedMapBuildings.Values.ToList())
        {
            if (!current.ContainsKey(new NetworkId(previous.NetworkId)))
            {
                events.Add(new BuildingRemoved(mapId, mapContext.Version, previous.NetworkId, tick));
                emittedMapBuildings.Remove(previous.NetworkId);
            }
        }

        emittedMapVersion = mapContext.Version;
    }

    private BuildingPlaced BuildPlacedEvent(NetworkId networkId, Placement placement, long eventTick)
    {
        var status = BuildMapBuilding(networkId, placement);
        return new BuildingPlaced(
            mapContext!.Options.MapId,
            mapContext.Version,
            networkId.Value,
            status.Kind,
            status.Name,
            status.District,
            status.X,
            status.Y,
            status.Width,
            status.Height,
            status.EntryX,
            status.EntryY,
            eventTick);
    }

    private void EmitMapGenerated(long eventTick)
    {
        if (mapContext is null)
            return;
        var options = mapContext.Options;
        Emit(new MapGenerated(
            options.MapId,
            mapContext.Version,
            options.Seed,
            options.Width,
            options.Height,
            options.TileSize,
            eventTick,
            mapContext.Generated.CanonicalSignature));
    }

    private void EmitAllMapBuildings(long eventTick)
    {
        if (mapContext is null)
            return;

        emittedMapBuildings.Clear();
        foreach (var pair in mapContext.Map.Placements.OrderBy(pair => pair.Key.Value))
        {
            var placed = BuildPlacedEvent(pair.Key, pair.Value, eventTick);
            Emit(placed);
            emittedMapBuildings[pair.Key.Value] = placed;
        }
        emittedMapVersion = mapContext.Version;
    }

    private static bool MapEventsEqual(BuildingPlaced a, BuildingPlaced b) =>
        a.Kind == b.Kind
        && a.Name == b.Name
        && a.District == b.District
        && a.X == b.X
        && a.Y == b.Y
        && a.Width == b.Width
        && a.Height == b.Height
        && a.EntryX == b.EntryX
        && a.EntryY == b.EntryY;

    /// <summary>
    /// Moves the social graph's queued facts onto this tick's event list (P1f). Called under the write lock by the
    /// tick loop, which is the only writer of the outbound channel; a queue overflow is counted by the sink and
    /// reported here rather than being allowed to grow.
    /// </summary>
    private void DrainSocialFacts(List<object> events)
    {
        socialFacts.Drain(events);

        var dropped = socialFacts.DroppedCount;
        if (dropped <= loggedDroppedSocialFacts)
            return;

        logger?.LogWarning(
            "Dropped {DroppedFacts} social fact(s) so far: the sink held more than its {Capacity} entries " +
            "before the tick drained it",
            dropped - loggedDroppedSocialFacts,
            Genelife.Social.SocialFactSink.Capacity);
        loggedDroppedSocialFacts = dropped;
    }

    private void DrainCommands()
    {
        while (queuedCommands.TryDequeue(out var command))
        {
            if (!processedMessageIds.Add(command.MessageId))
                continue;

            using (WriteLock())
            {
                if (!isRunning || world == null)
                    continue;

                switch (command.Type)
                {
                    case CommandType.CreateGenos:
                        if (command.Payload != null)
                        {
                            var parts = command.Payload.Split('|');
                            if (parts.Length >= 2)
                            {
                                var name = parts[0];
                                var age = int.TryParse(parts[1], out var a) ? a : 18;
                                var entity = world.Create(
                                    new GenName(name),
                                    new Needs(),
                                    new CurrentAction(ActionType.Idle, 0f),
                                    new Alive(age),
                                    new Location(0f, 0f),
                                    new SkillProfile(),
                                    new Health(HealthSystem.InitialForAge(age)),
                                    LifecycleFactory.Create(age, tick, clock, economy.Life.Policy)
                                );
                                var nid = new NetworkId(command.NetworkId.GetValueOrDefault());
                                world.Add(entity, nid);
                                if (mapContext is not null)
                                    MapSpawner.PlaceGenos(world, entity, mapContext, nid.Value);
                                economy.Life.Index.OnBorn(economy.Life.Policy.StageFor(age));
                            }
                        }
                        break;

                    case CommandType.DeleteGenos:
                        if (command.NetworkId.HasValue)
                        {
                            DestroyByNetworkId(world, command.NetworkId.Value);
                        }
                        break;

                    case CommandType.SetAction:
                        if (command.NetworkId.HasValue && command.Payload != null)
                        {
                            SetEntityAction(world, command.NetworkId.Value, command.Payload);
                        }
                        break;

                    case CommandType.CreateCompany:
                        if (command.Payload != null)
                        {
                            var entity = world.Create(new CompanyName(command.Payload));
                            var nid = new NetworkId(command.NetworkId.GetValueOrDefault());
                            world.Add(entity, nid);
                        }
                        break;

                    case CommandType.DeleteCompany:
                        if (command.NetworkId.HasValue)
                        {
                            DestroyByNetworkId(world, command.NetworkId.Value);
                        }
                        break;
                }
            }
        }
    }

    public Guid EnqueueAdminCommand(AdminCommand command)
    {
        if (!seenAdminCommands.TryAdd(command.CommandId, 0))
            return command.CommandId;

        adminCommands.Enqueue(command);
        return command.CommandId;
    }

    public CommandResult? GetCommandResult(Guid commandId)
    {
        return commandResults.TryGetValue(commandId, out var result) ? result : null;
    }

    /// <summary>
    /// Enqueues an admin mutation and blocks until the simulation tick applies
    /// it. Legacy admin endpoints need the created network id synchronously;
    /// routing through the queue keeps the request thread out of the world.
    /// </summary>
    public CommandResult ExecuteAdminCommandSync(AdminCommand command, TimeSpan? timeout = null)
    {
        if (!isRunning)
            throw new InvalidOperationException("Simulation is not running");

        var waiter = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        adminWaiters[command.CommandId] = waiter;
        EnqueueAdminCommand(command);

        // A duplicate command id may already have a result; complete immediately
        // instead of waiting for a drain that will not happen.
        if (commandResults.TryGetValue(command.CommandId, out var completed))
        {
            adminWaiters.TryRemove(command.CommandId, out _);
            return completed;
        }

        var wait = timeout ?? TimeSpan.FromSeconds(2);
        if (!waiter.Task.Wait(wait))
        {
            adminWaiters.TryRemove(command.CommandId, out _);
            throw new TimeoutException(
                $"Admin command {command.CommandId} was not applied within {wait.TotalMilliseconds:F0} ms.");
        }

        return waiter.Task.Result;
    }

    public bool TryReservePlayerCommand(string playerId)
    {
        if (string.IsNullOrWhiteSpace(playerId))
            return false;

        while (true)
        {
            if (!pendingPlayerCommands.TryGetValue(playerId, out var current))
            {
                if (pendingPlayerCommands.TryAdd(playerId, 1))
                    return true;
                continue;
            }

            if (current >= MaxPendingPlayerCommands)
                return false;
            if (pendingPlayerCommands.TryUpdate(playerId, current + 1, current))
                return true;
        }
    }

    public void ReleasePlayerCommand(string playerId)
    {
        if (string.IsNullOrWhiteSpace(playerId))
            return;

        while (pendingPlayerCommands.TryGetValue(playerId, out var current))
        {
            if (current <= 1)
            {
                if (pendingPlayerCommands.TryRemove(playerId, out _))
                    return;
            }
            else if (pendingPlayerCommands.TryUpdate(playerId, current - 1, current))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Marks a player present: their genoses stop being absent (needs resume
    /// decaying, the AI stops managing them) and their commands are accepted again.
    /// </summary>
    public void MarkPlayerConnected(string playerId)
    {
        if (string.IsNullOrWhiteSpace(playerId))
            return;

        connectedPlayers[playerId] = 0;
        disconnectedPlayers.TryRemove(playerId, out _);
    }

    /// <summary>
    /// Marks a player away: their genoses become absent (needs frozen, AI-managed)
    /// and their commands are rejected until they reconnect.
    /// </summary>
    public void MarkPlayerDisconnected(string playerId)
    {
        if (string.IsNullOrWhiteSpace(playerId))
            return;

        disconnectedPlayers[playerId] = 0;
        connectedPlayers.TryRemove(playerId, out _);
    }

    public PlayerCommandResult? GetPlayerCommandResult(Guid commandId) =>
        playerCommandResults.TryGetValue(commandId, out var result) ? result : null;

    public IReadOnlyList<PlayerCommandResult> GetPlayerCommandAudit(string playerId, int take = 20)
    {
        if (take <= 0 || !playerCommandAudit.TryGetValue(playerId, out var queue))
            return Array.Empty<PlayerCommandResult>();
        return queue.Reverse().Take(Math.Min(take, MaxAuditRowsPerPlayer)).ToArray();
    }

    private void DrainPlayerIntents()
    {
        if (commandQueue is null)
            return;

        commandQueue.Drain(intent =>
        {
            using (WriteLock())
            {
                if (!isRunning || world is null)
                    return;

                if (intent is PlayerActionIntent playerAction)
                {
                    ApplyPlayerAction(playerAction);
                    return;
                }

                if (mapContext is null || movementIndex is null)
                    return;

                if (intent is MoveIntent move)
                    ApplyMoveIntent(move);
                else if (intent is UseBuildingIntent use)
                    ApplyUseBuildingIntent(use);
            }
        });
    }

    private void ApplyPlayerAction(PlayerActionIntent intent)
    {
            playerIntents.ApplyPlayerAction(intent);
    }

    private void CompletePlayerCommand(
        PlayerActionIntent intent,
        PlayerCommandStatus status,
        string? code,
        string? message,
        bool applied)
    {
            playerIntents.CompletePlayerCommand(intent, status, code, message, applied);
    }

    private void OnPlayerRouteFailed(Entity genos)
    {
            playerIntents.OnPlayerRouteFailed(genos);
    }

    private void ApplyMoveIntent(MoveIntent intent)
    {
            playerIntents.ApplyMoveIntent(intent);
    }

    private void ApplyUseBuildingIntent(UseBuildingIntent intent)
    {
            playerIntents.ApplyUseBuildingIntent(intent);
    }

    private Entity ResolvePlayerGenos(string playerId, ulong networkId)
    {
            return playerIdentity.ResolvePlayerGenos(playerId, networkId);
    }

    public ulong GetPlayerGenosNetworkId(string playerId)
    {
        using (ReadLock()) 
        {
            return playerIdentity.GetPlayerGenosNetworkId(playerId);
        }
    }

    public TileCoord? GetPlayerTile(string playerId)
    {
        using (ReadLock()) 
        {
            return playerIdentity.GetPlayerTile(playerId);
        }
    }

    public ulong EnsurePlayerGenos(string playerId)
    {
        using (WriteLock()) 
        {
            return playerIdentity.EnsurePlayerGenos(playerId);
        }
    }

    public PlayerRespawnStatus RespawnPlayerAsChild(string playerId)
    {
        using (WriteLock()) 
        {
            return playerIdentity.RespawnPlayerAsChild(playerId);
        }
    }

    private PlayerRespawnStatus AttachRespawnChild(
        string playerId,
        PlayerProfile profile,
        Entity child)
    {
            return playerIdentity.AttachRespawnChild(playerId, profile, child);
    }


    private Entity? CreateContinuationGenos(string playerId)
    {
            return playerIdentity.CreateContinuationGenos(playerId);
    }

    private void RegisterPlayerGenos(string playerId, Entity entity)
    {
            playerIdentity.RegisterPlayerGenos(playerId, entity);
    }

    public void EnsurePlayerSpawn(string playerId)
    {
        using (WriteLock()) 
        {
            playerIdentity.EnsurePlayerSpawn(playerId);
        }
    }

    /// <summary>
    /// Builds schools, companies, housing and the requested population on the
    /// current map. Shared by the admin population command and the world reset so
    /// both paths behave identically.
    /// </summary>
    public PopulationGenerationResult GeneratePopulation(
        int totalGenoses,
        int seed = 1,
        int? adults = null,
        int? children = null)
    {
        using (WriteLock())
        {
            if (!isRunning || world is null || economy is null || employmentIndex is null)
                throw new InvalidOperationException("Simulation is not running.");

            var generator = new PopulationGenerator(
                world,
                networkIds,
                economy,
                employmentIndex,
                mapContext,
                relationshipIndex,
                relationshipService,
                relationshipOptions);
            return generator.Generate(totalGenoses, seed, adults, children, tick);
        }
    }

    /// <summary>
    /// Drops queued commands and feedback that belong to the world that is being
    /// replaced. Persistent player profiles and the world itself are left alone;
    /// Initialize resets those.
    /// </summary>
    public void ClearTransientState()
    {
        while (queuedCommands.TryDequeue(out _))
        {
        }

        commandQueue?.Drain(_ => { });

        while (adminCommands.TryDequeue(out var command))
        {
            if (adminWaiters.TryRemove(command.CommandId, out var waiter))
            {
                waiter.TrySetResult(new CommandResult(
                    command.CommandId,
                    false,
                    "The world was reset before the command was applied.",
                    null,
                    DateTimeOffset.UtcNow));
            }
        }

        commandResults.Clear();
        seenAdminCommands.Clear();
        while (intentRejections.TryDequeue(out _))
        {
        }

        while (playerLifecycleNotices.TryDequeue(out _))
        {
        }

        pendingPlayerCommands.Clear();
        playerCommandResults.Clear();
        playerCommandAudit.Clear();
        scheduleLog.Clear();
        actionLedgers.Clear();
    }

    private void RebuildMovementRequests()
    {
        if (world is null || mapContext is null || movementIndex is null)
            return;
        movementIndex.RebuildRequests(world, mapContext.Version);
    }

    private void DrainAdminCommands()
    {
        while (adminCommands.TryDequeue(out var command))
        {
            if (commandResults.TryGetValue(command.CommandId, out var existingResult))
            {
                if (adminWaiters.TryRemove(command.CommandId, out var existingWaiter))
                    existingWaiter.TrySetResult(existingResult);
                continue;
            }

            CommandResult result;
            using (WriteLock())
            {
                if (!isRunning || world == null || economy == null)
                {
                    result = new CommandResult(
                        command.CommandId,
                        false,
                        "Simulation is not running.",
                        null,
                        DateTimeOffset.UtcNow);
                }
                else
                {
                    try
                    {
                        var payload = ExecuteAdminCommand(world, command);
                        result = new CommandResult(
                            command.CommandId,
                            true,
                            null,
                            payload,
                            DateTimeOffset.UtcNow);
                    }
                    catch (Exception ex)
                    {
                        result = new CommandResult(
                            command.CommandId,
                            false,
                            ex.Message,
                            null,
                            DateTimeOffset.UtcNow);
                    }
                }
            }

            commandResults[command.CommandId] = result;
            if (adminWaiters.TryRemove(command.CommandId, out var waiter))
                waiter.TrySetResult(result);

            if (commandResults.Count > 1000)
                commandResults.Clear();
        }
    }

    private object? ExecuteAdminCommand(World world, AdminCommand command)
    {
            return adminPipeline.ExecuteAdminCommand(world, command);
    }

    private Entity ResolveGenos(World world, ulong networkId)
    {
            return adminPipeline.ResolveGenos(world, networkId);
    }

    private void EmitFamilyAdminAction(
        AdminCommand command,
        string action,
        ulong subjectA,
        ulong subjectB,
        ulong subjectC)
    {
            adminPipeline.EmitFamilyAdminAction(command, action, subjectA, subjectB, subjectC);
    }

    private Entity ResolveCompany(World world, ulong networkId)
    {
            return adminPipeline.ResolveCompany(world, networkId);
    }

    internal static ulong NetworkIdOf(World world, Entity entity) =>
        world.IsAlive(entity) && world.Has<NetworkId>(entity)
            ? world.Get<NetworkId>(entity).Value
            : 0UL;

    private void DestroyByNetworkId(World world, ulong networkId)
    {
            adminPipeline.DestroyByNetworkId(world, networkId);
    }

    private void SetEntityAction(World world, ulong networkId, string actionType)
    {
            adminPipeline.SetEntityAction(world, networkId, actionType);
    }

    public WorldSnapshot? GetLatestSnapshot()
    {
        return Volatile.Read(ref _latest);
    }

    public MapStatus BuildMapStatus()
    {
        using (WriteLock())
            return BuildMapStatusLocked();
    }

    /// <summary>
    /// The <see cref="BuildMapStatus"/> body, for callers that already hold the world — the
    /// read-locked /api/data build cannot take the write lock inside a read lock
    /// (<see cref="ReaderWriterLockSlim"/> forbids that upgrade), and the status is a pure read.
    /// </summary>
    private MapStatus BuildMapStatusLocked()
    {
        if (mapContext is null)
            return new MapStatus();

        var map = mapContext.Map;
        var options = map.Options;
        var result = new MapStatus
        {
            HasMap = true,
            MapId = options.MapId,
            Version = map.Version,
            LayoutVersion = options.Version,
            Seed = options.Seed,
            Width = options.Width,
            Height = options.Height,
            TileSize = options.TileSize,
            MinX = options.Bounds.MinX,
            MinY = options.Bounds.MinY,
            MaxX = options.Bounds.MaxX,
            MaxY = options.Bounds.MaxY,
            Buildings = map.Placements.Count,
            OccupiedTiles = map.OccupiedTileCount,
            ReservedTiles = map.ReservedTileCount,
            UnplacedBuildings = CountUnplacedBuildings()
        };

        if (world is null)
            return result;

        foreach (var pair in map.Placements.OrderBy(pair => pair.Key.Value))
            result.BuildingList.Add(BuildMapBuilding(pair.Key, pair.Value));

        result.HealthIssues = map.Reconcile(world).Count;
        result.Unplaced = BuildUnplacedBuildings();
        return result;
    }

    public MapSnapshot BuildMapSnapshot()
    {
        MapSnapshotCacheKey key;
        MapOptions options;
        GeneratedMap? layout;
        List<MapBuildingStatus> buildings;
        int version;

        using (WriteLock())
        {
            if (mapContext is null)
                return new MapSnapshot();

            options = mapContext.Options;
            layout = mapContext.Map.Layout;
            version = mapContext.Version;
            key = new MapSnapshotCacheKey(
                options.MapId,
                options.Version,
                options.Seed,
                options.Width,
                options.Height,
                options.TileSize,
                version);

            if (cachedMapSnapshot is not null && cachedMapSnapshotKey == key)
                return cachedMapSnapshot;

            buildings = new List<MapBuildingStatus>(mapContext.Map.Placements.Count);
            foreach (var pair in mapContext.Map.Placements.OrderBy(pair => pair.Key.Value))
                buildings.Add(BuildMapBuilding(pair.Key, pair.Value));
        }

        var snapshot = new MapSnapshot
        {
            MapId = options.MapId,
            Version = version,
            Seed = options.Seed,
            Width = options.Width,
            Height = options.Height,
            TileSize = options.TileSize,
            MinX = options.Bounds.MinX,
            MinY = options.Bounds.MinY,
            MaxX = options.Bounds.MaxX,
            MaxY = options.Bounds.MaxY,
            Tiles = layout is null || !MapChunkProtocol.WholeMapSnapshotSupported(options.Width, options.Height)
                ? new List<MapTileRun>()
                : BuildMapTileRuns(layout, options.Bounds, 0, 0),
            Buildings = buildings
        };

        using (WriteLock())
        {
            cachedMapSnapshot = snapshot;
            cachedMapSnapshotKey = key;
        }

        return snapshot;
    }

    public bool IsWholeMapSnapshotSupported()
    {
        using (WriteLock()) 
        {
            return mapTerrainReaders.IsWholeMapSnapshotSupported();
        }
    }

    /// <summary>
    /// Run-length encodes the tiles of one tile rectangle. The whole-map
    /// snapshot passes the world bounds with a zero origin (so runs keep world
    /// coordinates); a chunk passes its own 64×64 rect with the chunk's min
    /// corner as the origin (so runs are chunk-local). The
    /// algorithm is the historical per-row RLE unchanged — only its input domain
    /// shrinks, which is what makes a viewport servable without materialising the
    /// world.
    /// </summary>
    internal static List<MapTileRun> BuildMapTileRuns(GeneratedMap layout, MapBounds rect, int originX, int originY)
    {
        var runs = new List<MapTileRun>(Math.Max(1, rect.Height));
        if (rect.Width <= 0 || rect.Height <= 0)
            return runs;

        for (var y = rect.MinY; y <= rect.MaxY; y++)
        {
            var runStart = rect.MinX;
            var runFlags = layout.FlagsAt(new TileCoord(runStart, y));
            for (var x = rect.MinX + 1; x <= rect.MaxX; x++)
            {
                var flags = layout.FlagsAt(new TileCoord(x, y));
                if (flags == runFlags)
                    continue;

                runs.Add(new MapTileRun
                {
                    X = runStart - originX,
                    Y = y - originY,
                    Length = x - runStart,
                    Flags = runFlags.ToString()
                });
                runStart = x;
                runFlags = flags;
            }

            runs.Add(new MapTileRun
            {
                X = runStart - originX,
                Y = y - originY,
                Length = rect.MaxX - runStart + 1,
                Flags = runFlags.ToString()
            });
        }

        return runs;
    }

    public MapManifest BuildMapManifest()
    {
        using (WriteLock()) 
        {
            return mapTerrainReaders.BuildMapManifest();
        }
    }


    public MapChunkBatch? BuildMapChunks(int cxMin, int cyMin, int cxMax, int cyMax)
    {
        using (WriteLock()) 
        {
            return mapTerrainReaders.BuildMapChunks(cxMin, cyMin, cxMax, cyMax);
        }
    }

    public MapChunkVersions? BuildMapChunkVersions(int x0, int y0, int x1, int y1, int? since)
    {
        using (WriteLock()) 
        {
            return mapTerrainReaders.BuildMapChunkVersions(x0, y0, x1, y1, since);
        }
    }

    /// <summary>
    /// Applies one <b>terrain mutation command</b> — the one path by which the world's ground changes
    /// after generation (<c>docs/plans/worldgen-rewrite/README.md</c> §4 P3).
    ///
    /// <para>
    /// The command is validated and applied under the world <b>write lock</b>, exactly like the tick and
    /// like a building placement: a paint and a tick must never interleave, because the command reads a
    /// chunk, compares it and then writes. Returns <c>null</c> when no world is loaded or when the world
    /// carries no chunk store (a world restored from bytes — P4's business), so the endpoint answers a
    /// defined 409 instead of inventing one.
    /// </para>
    ///
    /// <para>
    /// <b>The store patches the plane the readers index.</b> Since ticket 0006 the world's tiles are one
    /// dense plane, and the store writes an edit straight into it, so <c>/api/map/chunks</c> (which reads
    /// through <see cref="GeneratedMap.FlagsAt"/>) serves the new ground with no invalidation step. The
    /// per-chunk callback is kept because <c>TerrainEditService</c> owns the seam, and
    /// <see cref="TileGrid.InvalidateChunk"/> is now a documented no-op — there is no chunk cache left to
    /// drop. The whole-map snapshot cache still has to go: it is keyed by spec hash, which an edit never
    /// moves.
    /// </para>    /// </summary>
    public TerrainEditResult? ApplyTerrainEdit(TerrainEditCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        using (WriteLock())
        {
            if (mapContext is null)
                return null;

            var store = mapContext.Generated.ChunkStore;
            if (store is null)
                return null;

            var layout = mapContext.Map.Layout;
            var service = new TerrainEditService(
                store,
                mapContext.Map,
                chunk => layout?.Tiles.InvalidateChunk(chunk));

            var result = service.Apply(command);

            if (result.Accepted && result.TilesChanged > 0)
            {
                // Keyed by spec hash + layout version, neither of which an edit moves: an edit is a
                // revision, not a regeneration. Drop it so a snapshot client sees the new ground too.
                cachedMapSnapshot = null;
            }

            return result;
        }
    }

    /// <summary>
    /// The coarse overview raster: one dominant-terrain code per chunk, in
    /// row-major RLE. Derived from the static terrain, so it is stable for a given
    /// spec hash and is computed once per world (the client fetches it once when
    /// the map opens).
    ///
    /// <para>
    /// Each chunk is decided by <see cref="ChunkTerrain.Dominant"/> in O(1) instead
    /// of by scanning its 4096 tiles, and the raster is built OUTSIDE the world
    /// write lock: it reads only the immutable generated terrain, so a map-open
    /// request never holds the tick loop behind it. The whole-world scan it
    /// replaced took the lock for over a minute and stalled the
    /// loop with it, dropping every catch-up tick past the backlog cap.
    /// </para>
    /// </summary>
    public MapOverview? BuildMapOverview()
    {
        GeneratedMap? layout;
        MapOptions options;
        string specHash;

        // Capture the immutable terrain under a short shared lock; the build itself
        // must NOT hold the world lock, because the tick loop needs it (see Tick).
        using (ReadLock())
        {
            if (mapContext is null)
                return null;

            specHash = mapContext.Generated.CanonicalSignature;
            if (cachedMapOverview is not null && cachedMapOverviewSpecHash == specHash)
                return cachedMapOverview;

            layout = mapContext.Map.Layout;
            options = mapContext.Options;
        }

        var bounds = options.Bounds;
        var columns = MapChunkProtocol.ChunksPerSide(options.Width);
        var rows = MapChunkProtocol.ChunksPerSide(options.Height);

        var overview = new MapOverview
        {
            SpecHash = specHash,
            OverviewEncodingVersion = MapChunkProtocol.OverviewEncodingVersion,
            ChunkSize = MapChunkProtocol.ChunkSize,
            Width = options.Width,
            Height = options.Height,
            Columns = columns,
            Rows = rows
        };

        for (var cy = 0; cy < rows; cy++)
        {
            var runStart = 0;
            var runClass = CellClass(layout, MapChunkProtocol.ChunkTileBounds(0, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY));

            for (var cx = 1; cx < columns; cx++)
            {
                var cellClass = CellClass(layout, MapChunkProtocol.ChunkTileBounds(cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY));
                if (cellClass == runClass)
                    continue;

                overview.Cells.Add(new MapOverviewRun { Row = cy, Start = runStart, Length = cx - runStart, Class = runClass });
                runStart = cx;
                runClass = cellClass;
            }

            overview.Cells.Add(new MapOverviewRun { Row = cy, Start = runStart, Length = columns - runStart, Class = runClass });
        }

        using (WriteLock())
        {
            // Publish only if the world was not regenerated while we built.
            if (mapContext is not null && mapContext.Generated.CanonicalSignature == specHash)
            {
                cachedMapOverview = overview;
                cachedMapOverviewSpecHash = specHash;
            }
        }

        return overview;
    }

    /// <summary>
    /// One chunk's overview class — the quantised built fraction via
    /// <see cref="ChunkTerrain.BuiltTiles"/>, O(1) for an in-bounds chunk. A null layout
    /// means no terrain was generated, which the client renders as empty country.
    /// </summary>
    private static string CellClass(GeneratedMap? layout, (int MinX, int MinY, int MaxX, int MaxY) chunk)
    {
        if (layout is null)
            return "Wild";

        var rect = new MapBounds(chunk.MinX, chunk.MinY, chunk.MaxX, chunk.MaxY);
        return ChunkTerrain.Classify(ChunkTerrain.BuiltTiles(layout, rect), rect.Area);
    }

    /// <summary>
    /// The world land-use raster: one land-use <b>fill index</b> per
    /// <see cref="MapChunkProtocol.LandUseTilesPerPixel"/>-tile cell, in row-major RLE — the
    /// whole-world GROUND COLOUR, as opposed to the overview's built-density class. Derived
    /// from the immutable generated terrain and the pass-7 land-use model, so it is stable for a
    /// given spec hash and computed once per world.
    ///
    /// <para>
    /// <b>Why the raster is finer than a chunk.</b> One cell per 64-tile chunk rounded a
    /// tile-scale edge warp (the generator warps land-use zone boundaries by a few tiles) onto
    /// the chunk lattice, so the client drew axis-aligned plates with dead-straight edges even
    /// though the per-tile field meandered. At 16 tiles per cell (1000×1000 for the 16 000-tile
    /// product world) the same warp bends a boundary between cells, which is what the ground
    /// colour has to show.
    /// </para>
    ///
    /// <para>
    /// Like the overview it is built OUTSIDE the world write lock (it reads only static terrain),
    /// so a map-open request never stalls the tick loop; each cell samples the fill of its cell's
    /// centre tile through the generator's OWN palette
    /// (<see cref="Genelife.Map.Generation.Palette.LandUsePalette.FillAt"/>), so the client
    /// colours the world with the generator's colours and invents nothing.
    /// </para>
    /// </summary>
    public MapLandUse? BuildMapLandUse()
    {
        GeneratedMap? layout;
        MapOptions options;
        string specHash;

        // Capture the immutable terrain under a short shared lock; the build itself must NOT
        // hold the world lock, because the tick loop needs it (see Tick).
        using (ReadLock())
        {
            if (mapContext is null)
                return null;

            specHash = mapContext.Generated.CanonicalSignature;
            if (cachedMapLandUse is not null && cachedMapLandUseSpecHash == specHash)
                return cachedMapLandUse;

            layout = mapContext.Map.Layout;
            options = mapContext.Options;
        }

        var field = layout?.LandUse;
        if (field is null)
            return null;

        var bounds = options.Bounds;
        var tilesPerPixel = MapChunkProtocol.LandUseTilesPerPixel;
        var columns = MapChunkProtocol.LandUseCellsPerSide(options.Width, tilesPerPixel);
        var rows = MapChunkProtocol.LandUseCellsPerSide(options.Height, tilesPerPixel);

        var landUse = new MapLandUse
        {
            SpecHash = specHash,
            LandUseEncodingVersion = MapChunkProtocol.LandUseEncodingVersion,
            ChunkSize = MapChunkProtocol.ChunkSize,
            TilesPerPixel = tilesPerPixel,
            Width = options.Width,
            Height = options.Height,
            Columns = columns,
            Rows = rows
        };

        var runs = new List<int>(capacity: columns * rows);
        for (var cy = 0; cy < rows; cy++)
        {
            var runStart = 0;
            var runFill = CellFill(field, 0, cy, bounds, tilesPerPixel);

            for (var cx = 1; cx < columns; cx++)
            {
                var cellFill = CellFill(field, cx, cy, bounds, tilesPerPixel);
                if (cellFill == runFill)
                    continue;

                runs.Add(cx - runStart);
                runs.Add(runFill);
                runStart = cx;
                runFill = cellFill;
            }

            runs.Add(columns - runStart);
            runs.Add(runFill);
        }

        landUse.Runs = runs;

        using (WriteLock())
        {
            // Publish only if the world was not regenerated while we built.
            if (mapContext is not null && mapContext.Generated.CanonicalSignature == specHash)
            {
                cachedMapLandUse = landUse;
                cachedMapLandUseSpecHash = specHash;
            }
        }

        return landUse;
    }

    /// <summary>
    /// One land-use raster cell's fill index — the generator's own fill for the cell's CENTRE
    /// tile (O(1) per cell, so the whole raster is O(cells)).
    /// </summary>
    private static int CellFill(
        Genelife.Map.Generation.Palette.LandUseField field,
        int cx,
        int cy,
        MapBounds bounds,
        int tilesPerPixel)
    {
        var centreX = bounds.MinX + cx * tilesPerPixel + tilesPerPixel / 2;
        var centreY = bounds.MinY + cy * tilesPerPixel + tilesPerPixel / 2;
        return field.FillIndexAt(
            Math.Min(centreX, bounds.MaxX),
            Math.Min(centreY, bounds.MaxY));
    }


    private readonly record struct MapSnapshotCacheKey(
        string MapId,
        int LayoutVersion,
        int Seed,
        int Width,
        int Height,
        float TileSize,
        int MapVersion);

    private List<MapUnplacedBuildingStatus> BuildUnplacedBuildings()
    {
            return mapBuildingReaders.BuildUnplacedBuildings();
    }

    public MapHealthStatus BuildMapHealth()
    {
        using (WriteLock()) 
        {
            return mapBuildingReaders.BuildMapHealth();
        }
    }

    public MapViewportStatus? BuildMapViewport(int minX, int minY, int maxX, int maxY)
    {
        using (WriteLock()) 
        {
            return mapBuildingReaders.BuildMapViewport(minX, minY, maxX, maxY);
        }
    }

    public MapBuildingStatus? BuildMapBuilding(ulong networkId)
    {
        using (WriteLock()) 
        {
            return mapBuildingReaders.BuildMapBuilding(networkId);
        }
    }

    public List<MapBuildingStatus> BuildMapBuildings(IReadOnlyList<ulong> ids)
    {
        using (WriteLock()) 
        {
            return mapBuildingReaders.BuildMapBuildings(ids);
        }
    }

    internal MapBuildingStatus BuildMapBuilding(NetworkId networkId, Placement placement)
    {
            return mapBuildingReaders.BuildMapBuilding(networkId, placement);
    }


    private int ObserveRevision(ulong networkId, string fingerprint)
    {
            return mapBuildingReaders.ObserveRevision(networkId, fingerprint);
    }

    private int CountUnplacedBuildings()
    {
            return mapBuildingReaders.CountUnplacedBuildings();
    }

    private MapSummaryStatus? BuildMapSummary()
    {
        // BuildMapStatusLocked, not BuildMapStatus: the caller (BuildWorldData) already holds
        // the read lock and ReaderWriterLockSlim refuses a read->write upgrade.
        var status = BuildMapStatusLocked();
        if (mapContext is null)
            return null;
        return new MapSummaryStatus
        {
            MapId = status.MapId,
            Version = status.Version,
            Buildings = status.Buildings,
            OccupiedTiles = status.OccupiedTiles,
            UnplacedBuildings = status.UnplacedBuildings,
            HealthIssues = status.HealthIssues
        };
    }

    public WorldDataStatus GetWorldData()
    {
        // Production serves the copy the snapshot consumer refreshes off the tick thread, so
        // this pure read never queues behind the tick's exclusive hold. Its own cost is ~20 ms
        // of world scans; as a request that took the WRITE lock it came back as >30 s when a
        // long hold was in the way (t_7a31c312). The payload names its own tick and capturedAt,
        // so a caller can still tell a current copy from a stale one.
        if (AsyncSnapshots)
        {
            var cached = Volatile.Read(ref cachedWorldData);
            // A copy that stopped refreshing (the consumer swallows its exceptions) must not
            // serve for ever: rebuild once it is more than two seconds behind the live tick.
            if (cached is not null && Volatile.Read(ref tick) - cached.Tick <= WorldDataMaxStaleTicks)
                return cached;
        }

        var built = BuildWorldData();
        if (AsyncSnapshots)
            Volatile.Write(ref cachedWorldData, built);
        return built;
    }

    /// <summary>
    /// Builds the <c>GET /api/data</c> payload under the READ lock: every query and collection in
    /// it is a read of live state, and sharing the read lock with other readers is correct.
    /// </summary>
    private WorldDataStatus BuildWorldData()
    {
        WorldSnapshot? snapshot;
        List<GenosStatus>? genosesFallback = null;
        List<CompanyStatus>? companiesFallback = null;
        var offices = new List<OfficeRecord>();
        var employees = new List<EmployeeRecord>();
        var postings = new List<PostingRecord>();
        var openSeatPostings = new List<Entity>();
        var applications = new List<ApplicationRecord>();
        var employeeCountsByCompany = new Dictionary<ulong, int>();
        long currentTick;
        bool running;

        using (ReadLock())
        {
            running = isRunning;
            currentTick = tick;

            if (!running || world == null)
            {
                return new WorldDataStatus
                {
                    Tick = currentTick,
                    Year = clock.YearOf(currentTick),
                    Month = clock.MonthOfYear(currentTick),
                    Day = clock.DayOfMonth(currentTick),
                    IsRunning = running,
                    CapturedAt = DateTimeOffset.UtcNow,
                    Map = BuildMapSummary(),
                    Schedule = BuildSchedule()
                };
            }

            var currentWorld = world;
            snapshot = _latest;
            if (snapshot is null)
            {
                genosesFallback = genosReadModels.BuildGenosSnapshots(currentWorld);
                companiesFallback = GenosSnapshotReadModels.BuildCompanySnapshots(currentWorld, employmentIndex ?? new EmploymentIndex());
            }

            var officeQuery = new QueryDescription().WithAll<Office>();
            currentWorld.Query(in officeQuery, (Entity entity, ref Office office) =>
            {
                offices.Add(new OfficeRecord(
                    entity,
                    GetNetworkId(currentWorld, entity),
                    office.OfficeName,
                    GetNetworkId(currentWorld, office.Company),
                    office.Capacity,
                    office.SeatsUsed,
                    office.OperatingCostPerCycle,
                    office.IsClosed));
            });

            var employeeQuery = new QueryDescription().WithAll<Employee>();
            currentWorld.Query(in employeeQuery, (Entity entity, ref Employee employee) =>
            {
                var companyNetworkId = GetNetworkId(currentWorld, employee.Company);
                employees.Add(new EmployeeRecord(
                    GetNetworkId(currentWorld, entity),
                    companyNetworkId,
                    employee.Office,
                    employee.Position,
                    employee.SalaryPerCycle));

                employeeCountsByCompany.TryGetValue(companyNetworkId, out var count);
                employeeCountsByCompany[companyNetworkId] = count + 1;
            });

            var postingQuery = new QueryDescription().WithAll<JobPosting>();
            currentWorld.Query(in postingQuery, (Entity entity, ref JobPosting posting) =>
            {
                postings.Add(new PostingRecord(
                    entity,
                    GetNetworkId(currentWorld, entity),
                    posting.Position,
                    GetNetworkId(currentWorld, posting.Company),
                    posting.Office,
                    posting.SalaryPerCycle,
                    posting.Requirements.ToString(),
                    posting.OpenSeats,
                    posting.TotalSeats,
                    posting.PostedAtTick,
                    posting.IsClosed));
            });

            var openPositionQuery = new QueryDescription().WithAll<OpenPosition>();
            currentWorld.Query(in openPositionQuery, (ref OpenPosition seat) =>
            {
                openSeatPostings.Add(seat.Posting);
            });

            var applicationQuery = new QueryDescription().WithAll<JobApplication>();
            currentWorld.Query(in applicationQuery, (ref JobApplication application) =>
            {
                applications.Add(new ApplicationRecord(
                    GetNetworkId(currentWorld, application.Applicant),
                    application.JobPosting,
                    GetNetworkId(currentWorld, application.Company),
                    application.Position,
                    application.Status.ToString(),
                    application.MatchScore,
                    application.ApplicationDate));
            });
        }

        var genoses = snapshot?.Genoses ?? genosesFallback ?? new List<GenosStatus>();
        var companies = snapshot?.Companies ?? companiesFallback ?? new List<CompanyStatus>();

        var result = new WorldDataStatus
        {
            Tick = currentTick,
            Year = clock.YearOf(currentTick),
            Month = clock.MonthOfYear(currentTick),
            Day = clock.DayOfMonth(currentTick),
            IsRunning = running,
            CapturedAt = DateTimeOffset.UtcNow,
            Genoses = genoses,
            Map = BuildMapSummary()
        };

        var genosNames = new Dictionary<ulong, string>();
        foreach (var genos in genoses)
            genosNames[genos.NetworkId] = genos.Name;

        var companyNames = new Dictionary<ulong, string>();
        foreach (var company in companies)
            companyNames[company.NetworkId] = company.Name;

        foreach (var company in companies)
        {
            result.Companies.Add(new CompanyStatus
            {
                NetworkId = company.NetworkId,
                Name = company.Name,
                EmployeeCount = employeeCountsByCompany.GetValueOrDefault(company.NetworkId),
                OfficeCount = company.OfficeCount,
                Balance = company.Balance,
                ReservedForPayroll = company.ReservedForPayroll,
                Arrears = company.Arrears,
                RevenueLastCycle = company.RevenueLastCycle,
                WagesLastCycle = company.WagesLastCycle,
                Solvency = company.Solvency
            });
        }

        var officeNames = new Dictionary<Entity, string>();
        foreach (var office in offices)
            officeNames[office.Entity] = office.Name;

        var employeeCountsByOffice = new Dictionary<Entity, int>();
        foreach (var employee in employees)
        {
            employeeCountsByOffice.TryGetValue(employee.Office, out var count);
            employeeCountsByOffice[employee.Office] = count + 1;
        }

        foreach (var office in offices)
        {
            companyNames.TryGetValue(office.CompanyNetworkId, out var companyName);
            result.Offices.Add(new OfficeStatus
            {
                NetworkId = office.NetworkId,
                Name = office.Name,
                CompanyNetworkId = office.CompanyNetworkId,
                Company = companyName ?? string.Empty,
                Capacity = office.Capacity,
                EmployeeCount = employeeCountsByOffice.GetValueOrDefault(office.Entity),
                OpenSeats = Math.Max(0, office.SeatsUsed - employeeCountsByOffice.GetValueOrDefault(office.Entity)),
                SeatsUsed = office.SeatsUsed,
                OperatingCost = office.OperatingCost.Units,
                IsClosed = office.IsClosed
            });
        }

        foreach (var employee in employees)
        {
            genosNames.TryGetValue(employee.GenosNetworkId, out var genosName);
            companyNames.TryGetValue(employee.CompanyNetworkId, out var companyName);

            result.Employees.Add(new EmployeeStatus
            {
                GenosNetworkId = employee.GenosNetworkId,
                Genos = genosName ?? string.Empty,
                CompanyNetworkId = employee.CompanyNetworkId,
                Company = companyName ?? string.Empty,
                Position = employee.Position,
                Salary = employee.Salary.Units
            });
        }

        var postingLookup = new Dictionary<Entity, PostingRecord>();
        foreach (var posting in postings)
            postingLookup[posting.Entity] = posting;

        var seatsByPosting = new Dictionary<Entity, int>();
        foreach (var postingEntity in openSeatPostings)
        {
            seatsByPosting.TryGetValue(postingEntity, out var count);
            seatsByPosting[postingEntity] = count + 1;
        }

        foreach (var postingEntity in openSeatPostings)
        {
            if (!postingLookup.TryGetValue(postingEntity, out var posting))
                continue;

            companyNames.TryGetValue(posting.CompanyNetworkId, out var companyName);
            officeNames.TryGetValue(posting.Office, out var officeName);

            result.OpenPositions.Add(new OpenPositionStatus
            {
                Position = posting.Position,
                Company = companyName ?? string.Empty,
                Office = officeName ?? string.Empty,
                Salary = posting.Salary.Units
            });
        }

        foreach (var posting in postings)
        {
            companyNames.TryGetValue(posting.CompanyNetworkId, out var companyName);
            officeNames.TryGetValue(posting.Office, out var officeName);

            result.JobPostings.Add(new JobPostingStatus
            {
                NetworkId = posting.NetworkId,
                Position = posting.Position,
                CompanyNetworkId = posting.CompanyNetworkId,
                Company = companyName ?? string.Empty,
                Office = officeName ?? string.Empty,
                Salary = posting.Salary.Units,
                Requirements = posting.Requirements,
                OpenPositions = seatsByPosting.GetValueOrDefault(posting.Entity),
                TotalSeats = posting.TotalSeats,
                PostedAtTick = posting.PostedAtTick,
                IsClosed = posting.IsClosed
            });
        }

        foreach (var application in applications)
        {
            genosNames.TryGetValue(application.ApplicantNetworkId, out var applicantName);

            var position = application.Position;
            var companyNetworkId = application.CompanyNetworkId;
            if (postingLookup.TryGetValue(application.JobPosting, out var posting))
            {
                if (string.IsNullOrEmpty(position))
                    position = posting.Position;
                if (companyNetworkId == 0)
                    companyNetworkId = posting.CompanyNetworkId;
            }

            companyNames.TryGetValue(companyNetworkId, out var companyName);

            result.JobApplications.Add(new JobApplicationStatus
            {
                Applicant = applicantName ?? string.Empty,
                ApplicantNetworkId = application.ApplicantNetworkId,
                Position = position,
                Company = companyName ?? string.Empty,
                Status = application.Status,
                MatchScore = application.MatchScore,
                ApplicationDate = application.ApplicationDate
            });
        }

        result.Economy = BuildEconomyStatusLocked();
        result.Housing = BuildHousingStatusLocked();
        result.Lifecycle = BuildLifecycleSummaryLocked();
        result.RecentLedger = BuildRecentLedger(200);
        result.Schedule = BuildSchedule();
        return result;
    }

    public ScheduleStatus BuildSchedule()
    {
        using (ReadLock()) 
        {
            return dayTimelineQueries.BuildSchedule();
        }
    }

    private void BuildScheduledLane(World currentWorld, long from, ScheduleStatus schedule)
    {
            dayTimelineQueries.BuildScheduledLane(currentWorld, from, schedule);
    }

    private void BuildCommittedLane(World currentWorld, long tick, ScheduleStatus schedule)
    {
            dayTimelineQueries.BuildCommittedLane(currentWorld, tick, schedule);
    }

    private void BuildRecordedLane(long tick, long from, ScheduleStatus schedule)
    {
            dayTimelineQueries.BuildRecordedLane(tick, from, schedule);
    }

    /// <summary>
    /// An operator places one genos on a tile (GLF-88). <b>Answers with the tile the genos now stands on</b>
    /// (read back after the move, never echoed from the request) and <b>refuses</b> an impossible tile with
    /// the existing vocabulary instead of clamping: outside the world is <c>out_of_range</c>, a wall or
    /// water is <c>invalid_state</c>, a dead genos <c>invalid_state</c>, no map <c>world_not_ready</c>, an
    /// unknown id <c>genos_not_found</c>. The refusal paths do not touch the world, so a caller that ignores
    /// the code still cannot believe a move happened.
    /// </summary>
    public AdminPlaceGenosResult AdminPlaceGenos(ulong networkId, TileCoord tile)
    {
        using (WriteLock())
        {
            if (world is null || mapContext is null)
                return new(AdminPlaceGenosOutcome.WorldNotReady, null);
            if (!networkIds.TryGetEntity(new NetworkId(networkId), out var genos) || !world.IsAlive(genos))
                return new(AdminPlaceGenosOutcome.GenosNotFound, null);
            if (world.Has<Dead>(genos))
                return new(AdminPlaceGenosOutcome.Dead, null);
            if (!mapContext.Map.IsInBounds(tile))
                return new(AdminPlaceGenosOutcome.OutsideWorld, null);
            if (!mapContext.Map.IsWalkable(tile))
                return new(AdminPlaceGenosOutcome.NotWalkable, null);

            MapSpawner.PlaceGenosAt(world, genos, mapContext, tile);

            // The answer is the OBSERVED position, not the request.
            var at = world.Has<TilePosition>(genos) ? world.Get<TilePosition>(genos).Tile : tile;
            var location = world.Has<Location>(genos) ? world.Get<Location>(genos).Position : default;
            return new(
                AdminPlaceGenosOutcome.Moved,
                new AdminPlaceGenosStatus(networkId, at.X, at.Y, location.X, location.Y));
        }
    }

    public GenosDayStatus? BuildGenosDay(ulong networkId)
    {
        using (ReadLock()) 
        {
            return dayTimelineQueries.BuildGenosDay(networkId);
        }
    }




    public EconomyStatus BuildEconomyStatus()
    {
        using (WriteLock()) 
        {
            return economyQueries.BuildEconomyStatus();
        }
    }

    private EconomyStatus BuildEconomyStatusLocked()
    {
            return economyQueries.BuildEconomyStatusLocked();
    }

    public List<LedgerEntryStatus> BuildRecentLedger(
        int take = 200,
        ulong? entityId = null,
        string? kind = null)
    {
            return economyQueries.BuildRecentLedger(take, entityId, kind);
    }

    public FiscalStatus BuildFiscalStatus()
    {
            return economyQueries.BuildFiscalStatus();
    }

    public List<EconomySnapshotStatus> BuildMetricHistory(int years = 20)
    {
            return economyQueries.BuildMetricHistory(years);
    }

    public HousingStatus BuildHousingStatus()
    {
        using (WriteLock()) 
        {
            return housingQueries.BuildHousingStatus();
        }
    }

    private HousingStatus BuildHousingStatusLocked()
    {
            return housingQueries.BuildHousingStatusLocked();
    }

    public LifecycleStatus BuildLifecycleStatus()
    {
        using (WriteLock()) 
        {
            return lifecycleQueries.BuildLifecycleStatus();
        }
    }

    public LifecycleStatus BuildLifecycleSummary()
    {
        using (WriteLock()) 
        {
            return lifecycleQueries.BuildLifecycleSummary();
        }
    }

    private LifecycleStatus BuildLifecycleSummaryLocked()
    {
            return lifecycleQueries.BuildLifecycleSummaryLocked();
    }

    public ConsumptionOverviewStatus BuildConsumptionOverview()
    {
        using (WriteLock()) 
        {
            return economyQueries.BuildConsumptionOverview();
        }
    }

    public IReadOnlyList<UtilityNetworkStatus> BuildConsumptionNetworks()
    {
        using (WriteLock()) 
        {
            return economyQueries.BuildConsumptionNetworks();
        }
    }

    public ConsumptionHouseholdPage BuildConsumptionHouseholds(
        int take = 100,
        int skip = 0,
        string? level = null)
    {
        using (WriteLock()) 
        {
            return economyQueries.BuildConsumptionHouseholds(take, skip, level);
        }
    }

    public ConsumptionStorePage BuildConsumptionStores(int take = 100, int skip = 0)
    {
        using (WriteLock()) 
        {
            return economyQueries.BuildConsumptionStores(take, skip);
        }
    }

    public PlayerPresenceDto? BuildPlayerPresence(string playerId)
    {
        using (WriteLock()) 
        {
            return playerQueries.BuildPlayerPresence(playerId);
        }
    }

    public IReadOnlyList<PlayerPresenceDto> BuildPlayerPresence(IReadOnlyCollection<string> playerIds)
    {
            return playerQueries.BuildPlayerPresence(playerIds);
    }

    public AppearancePage BuildAppearancePage(int take = 100, int skip = 0, string? search = null)
    {
        using (WriteLock()) 
        {
            return playerQueries.BuildAppearancePage(take, skip, search);
        }
    }

    public AppearanceGenosStatus? BuildAppearance(ulong genosNetworkId)
    {
        using (WriteLock()) 
        {
            return playerQueries.BuildAppearance(genosNetworkId);
        }
    }

    public GenosCausesStatus? BuildCauses(ulong genosNetworkId)
    {
        using (ReadLock()) 
        {
            return playerQueries.BuildCauses(genosNetworkId);
        }
    }

    public PlayerPayslipsStatus? BuildPayslips(ulong genosNetworkId, int take)
    {
        using (ReadLock()) 
        {
            return playerQueries.BuildPayslips(genosNetworkId, take);
        }
    }

    /// <summary>
    /// The caller's own household for the genos sheet (D-V8-2, GLF-14): the household the genos belongs
    /// to, the dwelling it occupies, and every member with their role and their own cause lines.
    ///
    /// <para>
    /// This is the player-policy read. It takes no caller and resolves no ownership on purpose — the
    /// endpoint has already proved the genos is the caller's own, so reaching another household is not a
    /// case this method can express. The 403 lives at the edge, where it can be seen and tested, not
    /// buried here where a second caller could pass a foreign id and get data.
    /// </para>
    ///
    /// <para>
    /// Facts only: names, roles and cause codes. A member with no causes gets an empty list, never a
    /// sentence — the client owns the phrasing (GDD ch.08 §8.5(2)).
    /// </para>
    /// </summary>
    /// <summary>
    /// One building's interior plan for one caller (GLF-7; track-05 spec §6). A dwelling is served only to
    /// the household that rents it — <c>not_owner</c> otherwise, never a hall-only or redacted plan (god's
    /// ruling, D-V8-2's reason: a partially-served plan is a client special case). A non-dwelling is public
    /// and needs no claim. Null with a code when the building or the caller's own genos is missing.
    ///
    /// <para>
    /// The plan is derived from persisted facts only — kind, footprint, revision, unit id/tier/capacity,
    /// household members — and <c>specHash</c> excludes rent, arrears, pantry, tick and occupancy by
    /// construction. No schema change, nothing persisted.
    /// </para>
    /// </summary>
    public InteriorPlanDto? BuildInteriorPlan(ulong buildingNetworkId, ulong ownGenosNetworkId, out string? refusalCode)
    {
        refusalCode = null;

        using (WriteLock())
        {
            if (mapContext is null || world is null || economy is null ||
                !mapContext.Map.TryGetPlacement(new NetworkId(buildingNetworkId), out var placement))
                return null;

            var status = BuildMapBuilding(new NetworkId(buildingNetworkId), placement);

            var unitId = (ulong?)null;
            var unitTier = (HousingTier?)null;
            var unitCapacity = (int?)null;
            IReadOnlyList<InteriorOccupantDto>? occupants = null;
            var isVenue = networkIds.TryGetEntity(new NetworkId(buildingNetworkId), out var entity) &&
                          world.IsAlive(entity) && world.Has<SocialVenue>(entity);

            var isDwelling = world.Has<Property>(entity);
            var callerRentsThisProperty = false;
            InteriorPantryDto? pantry = null;

            // The venue's own mask, so the plan publishes only tags the server could satisfy (spec §2.1,
            // GLF-36): a shelter with no PlayGame publishes no play-game tag on its bench.
            IReadOnlyList<string>? venueActivities = null;
            if (isVenue)
            {
                var mask = world.Get<SocialVenue>(entity).Activities;
                var allowed = new List<string>(5);
                if ((mask & VenueActivityMask.Sit) != 0) allowed.Add("Sit");
                if ((mask & VenueActivityMask.Talk) != 0) allowed.Add("Talk");
                if ((mask & VenueActivityMask.ShareMeal) != 0) allowed.Add("ShareMeal");
                if ((mask & VenueActivityMask.PlayGame) != 0) allowed.Add("PlayGame");
                if ((mask & VenueActivityMask.Cheer) != 0) allowed.Add("Cheer");
                venueActivities = allowed;
            }

            if (isDwelling && ownGenosNetworkId != 0 &&
                networkIds.TryGetEntity(new NetworkId(ownGenosNetworkId), out var ownGenos) &&
                world.IsAlive(ownGenos) && world.Has<HouseholdMember>(ownGenos))
            {
                var householdEntity = world.Get<HouseholdMember>(ownGenos).Household;
                var unit = economy.Housing.UnitOf(householdEntity);
                if (unit != Entity.Null && world.IsAlive(unit) && world.Has<HousingUnit>(unit) &&
                    world.Get<HousingUnit>(unit).Property == entity)
                {
                    var housingUnit = world.Get<HousingUnit>(unit);
                    unitId = GetNetworkId(world, unit);
                    unitTier = housingUnit.Tier;
                    unitCapacity = housingUnit.Capacity;
                    occupants = HouseholdOccupants(householdEntity);
                    callerRentsThisProperty = true;

                    // The larder: facts already persisted on the household, plus the ids ConsumeItem accepts.
                    // No catalog table is copied to the client — ids only, the client phrases the rest.
                    if (world.Has<HouseholdPantry>(householdEntity))
                    {
                        var persisted = world.Get<HouseholdPantry>(householdEntity);
                        pantry = new InteriorPantryDto(
                            persisted.FoodUnits,
                            persisted.HouseholdGoods,
                            new[] { PlayerCatalog.FoodId, PlayerCatalog.HouseholdGoodsId });
                    }
                }
            }

            // GLF-19: what is already persisted, published as a read. The dwelling's larder and the store's
            // shelf are mutable facts that move without changing the plan, so they ride beside the plan and
            // never inside specHash. A home's pantry is only read after InteriorPlanAccessPolicy allows it.
            InteriorShopDto? shop = null;
            if (placement.Kind is BuildingKind.Store)
            {
                var shelf = new List<(int ItemIndex, InteriorShopItemDto Row)>();
                world.Query(in new QueryDescription().WithAll<StoreInventory, StoreStockLink>(),
                    (ref StoreInventory inventory, ref StoreStockLink link) =>
                    {
                        if (link.Store != entity)
                            return;
                        if (inventory.ItemIndex < 0 || inventory.ItemIndex >= GroceryCatalog.Items.Count)
                            return;
                        shelf.Add((
                            inventory.ItemIndex,
                            new InteriorShopItemDto(
                                GroceryCatalog.Items[inventory.ItemIndex].Id,
                                inventory.Stock,
                                (int)inventory.CurrentPrice.Cents)));
                    });
                shelf.Sort((a, b) => a.ItemIndex.CompareTo(b.ItemIndex));
                shop = new InteriorShopDto(buildingNetworkId, shelf.Select(row => row.Row).ToList());
            }

            // The decision is InteriorPlanAccessPolicy's, not this method's: a dwelling is served only to
            // the household that rents it (not_owner otherwise — not 404, not hall-only, not redacted), and
            // a non-dwelling is public. One rule, pure, unit-tested where CI's gate can run it.
            switch (InteriorPlanAccessPolicy.Decide(ownGenosNetworkId, isDwelling, callerRentsThisProperty))
            {
                case InteriorPlanAccess.NotOwner:
                    refusalCode = PlayerRefusal.NotOwner.WireCode();
                    return null;
                case InteriorPlanAccess.NoGenos:
                    refusalCode = PlayerRefusal.GenosNotFound.WireCode();
                    return null;
            }

            return InteriorPlanBuilder.Build(new InteriorPlanSource(
                buildingNetworkId,
                placement.Kind,
                placement.Footprint.Width,
                placement.Footprint.Height,
                status.Revision,
                unitId,
                unitTier,
                unitCapacity,
                occupants,
                isVenue,
                venueActivities,
                pantry,
                shop));
        }
    }

    private IReadOnlyList<InteriorOccupantDto> HouseholdOccupants(Entity householdEntity)
    {
            return playerQueries.HouseholdOccupants(householdEntity);
    }

    public PlayerHouseholdStatus? BuildPlayerHousehold(ulong genosNetworkId)
    {
        using (ReadLock()) 
        {
            return playerQueries.BuildPlayerHousehold(genosNetworkId);
        }
    }

    /// <summary>
    /// The household ledger (item 67): the caller's own household as the M03 screen reads it — header,
    /// members, the month's money, the dwelling, the pantry, the lineage record and the continuity rule.
    /// <c>null</c> when the genos does not exist, is not alive, or belongs to no household.
    /// </summary>
    public HouseholdLedgerStatus? BuildHouseholdLedger(ulong genosNetworkId)
    {
        using (ReadLock())
        {
            return householdLedgerQueries.Build(genosNetworkId);
        }
    }

    public AppearanceFamilyStatus? BuildAppearanceFamily(ulong genosNetworkId)
    {
        using (WriteLock()) 
        {
            return playerQueries.BuildAppearanceFamily(genosNetworkId);
        }
    }

    private void AddMember(
        List<AppearanceFamilyMemberStatus> members,
        HashSet<Entity> seen,
        Entity entity,
        string relation,
        AppearanceDescriptor focal)
    {
            playerQueries.AddMember(members, seen, entity, relation, focal);
    }

    public AppearanceGenosStatus? BuildOwnAppearance(string playerId)
    {
        using (WriteLock()) 
        {
            return playerQueries.BuildOwnAppearance(playerId);
        }
    }

    public PlayerOverviewStatus BuildPlayerOverview()
    {
        using (WriteLock()) 
        {
            return playerQueries.BuildPlayerOverview();
        }
    }

    public PlayerLifePage BuildPlayerLives(
        int take = 100,
        int skip = 0,
        string? search = null,
        string? state = null)
    {
        using (WriteLock()) 
        {
            return playerQueries.BuildPlayerLives(take, skip, search, state);
        }
    }

    public ActionCatalogue? BuildActionCatalogue(string playerId, ActionCatalogueRequest request)
    {
        using (WriteLock()) 
        {
            return playerQueries.BuildActionCatalogue(playerId, request);
        }
    }

    public ActionCatalogue? BuildPlayerActionCatalogue(string playerId) =>
        playerQueries.BuildPlayerActionCatalogue(playerId);

    public PlayerLifeStatus? BuildPlayerLife(string playerId)
    {
        using (WriteLock()) 
        {
            return playerQueries.BuildPlayerLife(playerId);
        }
    }

    public IReadOnlyList<PlayerInvitationStatus> BuildPlayerInvitations(string playerId)
    {
        using (WriteLock()) 
        {
            return playerQueries.BuildPlayerInvitations(playerId);
        }
    }

    private Money WagePerDay(Money salaryPerCycle) =>
        playerQueries.WagePerDay(salaryPerCycle);

    private PlayerLifeStatus BuildPlayerLifeStatus(PlayerProfile profile, Func<SeatMarket> seats)
    {
            return playerQueries.BuildPlayerLifeStatus(profile, seats);
    }

    private IEnumerable<PlayerInvitationStatus> PendingInvitations(Entity genos)
    {
            return playerQueries.PendingInvitations(genos);
    }

    private int CountPendingPlayerInvitations()
    {
            return playerQueries.CountPendingPlayerInvitations();
    }


    public FamilyStatus BuildFamilyStatus()
    {
        using (WriteLock()) 
        {
            return familyQueries.BuildFamilyStatus();
        }
    }

    public List<FamilyHealthCheckStatus> BuildFamilyHealth() =>
        familyQueries.BuildFamilyHealth();

    public FamilyPerformanceStatus BuildFamilyPerformanceStatus()
    {
        using (WriteLock()) 
        {
            return familyQueries.BuildFamilyPerformanceStatus();
        }
    }


    public TraitDistributionStatus BuildTraitDistribution()
    {
        using (WriteLock()) 
        {
            return familyQueries.BuildTraitDistribution();
        }
    }

    public List<HouseholdCompositionStatus> BuildHouseholdCompositions()
    {
        using (WriteLock()) 
        {
            return familyQueries.BuildHouseholdCompositions();
        }
    }

    private int relationshipsCount(Func<Entity, bool> predicate)
    {
            return familyQueries.relationshipsCount(predicate);
    }

    public List<PregnancyStatusDto> BuildPregnancies() =>
        familyQueries.BuildPregnancies();

    public PregnancyPageStatus BuildPregnancyPage(bool activeOnly = false, int take = 500, int skip = 0)
    {
        using (WriteLock()) 
        {
            return familyQueries.BuildPregnancyPage(activeOnly, take, skip);
        }
    }

    public PregnancyStatusDto? BuildPregnancy(ulong pregnancyId)
    {
        using (WriteLock()) 
        {
            return familyQueries.BuildPregnancy(pregnancyId);
        }
    }

    public List<PregnancyStatusDto> BuildPregnanciesForGenos(ulong genosId)
    {
        using (WriteLock()) 
        {
            return familyQueries.BuildPregnanciesForGenos(genosId);
        }
    }

    private PregnancyStatusDto BuildPregnancyStatus(Pregnancy pregnancy, ulong networkId)
    {
            return familyQueries.BuildPregnancyStatus(pregnancy, networkId);
    }

    public List<ChildStatusDto> BuildChildren() =>
        familyQueries.BuildChildren();

    public ChildPageStatus BuildChildPage(
        string? ageBand = null,
        ulong? guardianId = null,
        int take = 500,
        int skip = 0)
    {
        using (WriteLock()) 
        {
            return familyQueries.BuildChildPage(ageBand, guardianId, take, skip);
        }
    }

    public ChildStatusDto? BuildChild(ulong childId)
    {
        using (WriteLock()) 
        {
            return familyQueries.BuildChild(childId);
        }
    }

    public List<ChildStatusDto> BuildChildrenForGenos(ulong genosId)
    {
        using (WriteLock()) 
        {
            return familyQueries.BuildChildrenForGenos(genosId);
        }
    }

    private ChildStatusDto BuildChildStatus(Entity entity, Alive alive, ulong networkId)
    {
            return familyQueries.BuildChildStatus(entity, alive, networkId);
    }


    public List<GuardianshipStatusDto> BuildGuardianships()
    {
        using (WriteLock()) 
        {
            return familyQueries.BuildGuardianships();
        }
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
        using (WriteLock()) 
        {
            return familyQueries.BuildFamilyGenoses(take, skip, stage, partnered, hasChildren, householdId, name);
        }
    }

    public FamilyGenosDetailStatus? BuildFamilyGenos(ulong genosId)
    {
        using (WriteLock()) 
        {
            return familyQueries.BuildFamilyGenos(genosId);
        }
    }

    private FamilyGenosStatus BuildFamilyGenosStatus(
        Entity entity,
        Alive alive,
        GenName genosName,
        ulong networkId,
        LifeStage stage,
        Entity household,
        ulong householdNetworkId)
    {
            return familyQueries.BuildFamilyGenosStatus(entity, alive, genosName, networkId, stage, household, householdNetworkId);
    }

    public FamilyRelationshipPage BuildFamilyRelationships(
        ulong? genosId = null,
        string? kind = null,
        string? source = null,
        int take = 100,
        int skip = 0)
    {
        using (WriteLock()) 
        {
            return familyQueries.BuildFamilyRelationships(genosId, kind, source, take, skip);
        }
    }

    private string NameOf(Entity entity) =>
        familyQueries.NameOf(entity);

    public AttractionExplanationStatus BuildAttractionExplanation(ulong genosId, ulong candidateId)
    {
        using (WriteLock()) 
        {
            return familyQueries.BuildAttractionExplanation(genosId, candidateId);
        }
    }

    public List<GenosLifecycleStatus> BuildLifecycleGenoses(int take = 500, int skip = 0, string? stageFilter = null)
    {
        using (WriteLock()) 
        {
            return lifecycleQueries.BuildLifecycleGenoses(take, skip, stageFilter);
        }
    }

    public List<SchoolStatus> BuildSchools()
    {
        using (WriteLock()) 
        {
            return lifecycleQueries.BuildSchools();
        }
    }

    public PensionStatus BuildPensions(bool includeMembers = true)
    {
        using (WriteLock()) 
        {
            return lifecycleQueries.BuildPensions(includeMembers);
        }
    }

    public List<MortalityRecordStatus> BuildMortality(int take = 100)
    {
        using (WriteLock()) 
        {
            return lifecycleQueries.BuildMortality(take);
        }
    }

    public List<PopulationSnapshotStatus> BuildPopulationHistory(int years = 20)
    {
        using (WriteLock()) 
        {
            return lifecycleQueries.BuildPopulationHistory(years);
        }
    }

    public LifecycleOverviewResponse BuildLifecycleOverview() =>
        lifecycleQueries.BuildLifecycleOverview();




    public List<HousingPropertyStatus> BuildHousingProperties()
    {
        using (WriteLock()) 
        {
            return housingQueries.BuildHousingProperties();
        }
    }

    public List<HouseholdStatus> BuildHouseholds()
    {
        using (WriteLock()) 
        {
            return housingQueries.BuildHouseholds();
        }
    }

    public List<HousingRentRollStatus> BuildHousingRentRoll()
    {
        using (WriteLock()) 
        {
            return housingQueries.BuildHousingRentRoll();
        }
    }

    public List<HousingConstructionStatus> BuildHousingConstructionProjects()
    {
        using (WriteLock()) 
        {
            return housingQueries.BuildHousingConstructionProjects();
        }
    }

    public List<HousingSnapshotStatus> BuildHousingMetricHistory(int years = 20)
    {
            return housingQueries.BuildHousingMetricHistory(years);
    }







    public MetricsSnapshot GetMetricsSnapshot()
    {
        using (ReadLock())
        {
            return metrics.Snapshot();
        }
    }

    public T ExecuteWithWorld<T>(Func<World, T> operation)
    {
        using (WriteLock())
        {
            if (world == null)
                throw new InvalidOperationException("Simulation is not running");
            return operation(world);
        }
    }

    /// <summary>
    /// <see cref="ExecuteWithWorld{T}"/> for a <b>read</b>: runs <paramref name="operation"/> against
    /// the world under the world lock, or returns <c>null</c> when no world is loaded.
    ///
    /// <para>
    /// A read has nothing to fail on when there is no world — the honest answer is "no world", which
    /// is what the caller turns into an empty result. This is the read path's answer under P0b (a
    /// request never consults Postgres): the world in memory is the only source, and its absence is a
    /// state rather than a reason to throw or to read the last saved documents.
    /// </para>
    /// </summary>
    public T? TryExecuteWithWorld<T>(Func<World, T?> operation) where T : class
    {
        using (WriteLock())
        {
            if (world == null)
                return null;
            return operation(world);
        }
    }

    public bool TryGetEntity(NetworkId networkId, out Entity entity)
    {
        using (ReadLock())
        {
            if (world == null)
            {
                entity = default;
                return false;
            }

            if (networkIds.TryGetEntity(networkId, out entity) && world.IsAlive(entity))
                return true;

            // Fallback for entities created without going through the registry
            // (tests and administrative tooling). Keeps behavior identical to
            // the previous full scan while the hot path uses the map.
            var result = Entity.Null;
            var found = false;
            var query = new QueryDescription().WithAll<NetworkId>();
            world.Query(in query, (Entity e, ref NetworkId nid) =>
            {
                if (!found && nid.Value == networkId.Value)
                {
                    result = e;
                    found = true;
                }
            });

            entity = result;
            return found && world.IsAlive(entity);
        }
    }

    public bool IsAlive(Entity entity)
    {
        using (ReadLock())
        {
            return world != null && world.IsAlive(entity);
        }
    }

    public string? GetOwnerPlayerId(Entity entity)
    {
        using (ReadLock())
        {
            if (world == null || !world.IsAlive(entity))
                return null;

            if (world.Has<PlayerControlled>(entity))
            {
                ref var pc = ref world.Get<PlayerControlled>(entity);
                return pc.PlayerId;
            }

            return null;
        }
    }

    public bool SetOwner(Entity entity, string playerId)
    {
        using (WriteLock())
        {
            if (world == null || !world.IsAlive(entity))
                return false;

            if (world.Has<PlayerControlled>(entity))
            {
                ref var pc = ref world.Get<PlayerControlled>(entity);
                pc.PlayerId = playerId;
            }
            else
            {
                world.Add(entity, new PlayerControlled(playerId));
            }

            return true;
        }
    }

    public bool RemoveOwner(Entity entity)
    {
        using (WriteLock())
        {
            if (world == null || !world.IsAlive(entity) || !world.Has<PlayerControlled>(entity))
                return false;

            world.Remove<PlayerControlled>(entity);
            return true;
        }
    }

    private List<GenosStatus> BuildGenosSnapshots(World world)
    {
            return genosReadModels.BuildGenosSnapshots(world);
    }

    /// <summary>
    /// <summary>
    /// The agents' draw positions for one tile rectangle (or the whole world when
    /// no rectangle is given), stamped with the simulation tick they were read at.
    ///
    /// <para>
    /// This is its OWN resource, not part of the map protocol. Agents move every
    /// tick, so their positions cannot ride the static, cacheable chunk batch:
    /// that would either force a batch rebuild per tick or serve stale tiles.
    /// </para>
    ///
    /// <para>
    /// The read never takes the world lock. <see cref="PublishSnapshot"/> publishes an
    /// immutable whole-world batch with every snapshot (off the tick thread when
    /// <see cref="AsyncSnapshots"/> is on), and a request only filters that copy — so its
    /// cost is the scan of the agents, not whatever currently holds the exclusive lock.
    /// That distinction is the whole bug t_7a31c312: the tick, the periodic save and a
    /// long boundary pass all hold the write lock for hundreds of milliseconds to seconds,
    /// and a 5 ms read queued behind one of them came back as a 27 s request. The
    /// <c>asOfTick</c> stamp names the tick the published copy was read at, so a caller can
    /// still tell a current payload from a stale one.
    /// </para>
    ///
    /// <para>
    /// Filtering is by the agent's <see cref="TilePosition"/> with an inclusive
    /// <c>[min, max]</c> rectangle, so a client that passes the tile rect it is
    /// drawing gets exactly the agents whose tile is inside it. When
    /// <paramref name="minX"/>..<paramref name="maxY"/> are all null the whole
    /// population is returned (about 5000 rows — the caller decides whether it
    /// wants that cost, see the endpoint). A partially-specified rect is rejected
    /// by the endpoint, not here.
    /// </para>
    ///
    /// <para>
    /// With no published batch (the world has not ticked yet, a test drives the engine
    /// directly, or the last publish failed) it falls back to the locked scan, which is
    /// the original behaviour and keeps the loud "positions are degenerate" failures.
    /// </para>
    /// </summary>
    public GenosPositionBatch BuildGenosPositions(int? minX, int? minY, int? maxX, int? maxY)
    {
        var published = genosReadModels.Published;
        if (published is not null)
            return GenosSnapshotReadModels.ProjectPositions(published, minX, minY, maxX, maxY);

        using (WriteLock())
        {
            return GenosSnapshotReadModels.ProjectPositions(GenosSnapshotReadModels.CollectPositions(world, tick), minX, minY, maxX, maxY);
        }
    }



    private ulong? PlacedBuildingNetworkId(World world, Entity building)
    {
        if (building == Entity.Null || !world.IsAlive(building) || !world.Has<Placement>(building))
            return null;

        return networkIds.TryGetNetworkId(building, out var networkId) ? networkId.Value : null;
    }

    private AppearanceDto? GetCachedAppearance(World world, Entity entity)
    {
            return genosReadModels.GetCachedAppearance(world, entity);
    }


    internal static decimal Median(List<decimal> values)
    {
        if (values.Count == 0)
            return 0m;
        values.Sort();
        var middle = values.Count / 2;
        return values.Count % 2 == 0
            ? (values[middle - 1] + values[middle]) / 2m
            : values[middle];
    }

    internal static decimal Median(List<int> values)
    {
        if (values.Count == 0)
            return 0m;
        var middle = values.Count / 2;
        return values.Count % 2 == 0
            ? (values[middle - 1] + values[middle]) / 2m
            : values[middle];
    }

    internal static ulong? NullableId(World world, Entity entity)
    {
        var id = GetNetworkId(world, entity);
        return id == 0 ? null : id;
    }

    internal static string Name(World world, Entity entity)
    {
        if (entity == Entity.Null || !world.IsAlive(entity))
            return string.Empty;
        if (world.Has<GenName>(entity))
            return world.Get<GenName>(entity).Name;
        if (world.Has<CompanyName>(entity))
            return world.Get<CompanyName>(entity).Name;
        return string.Empty;
    }

    internal static string HeadName(World world, Entity household)
    {
        if (!world.IsAlive(household) || !world.Has<Household>(household))
            return string.Empty;
        return Name(world, world.Get<Household>(household).Head);
    }

    internal static string OwnerName(World world, Entity owner)
    {
        if (owner == Entity.Null || !world.IsAlive(owner))
            return "Municipality";
        if (world.Has<CompanyName>(owner))
            return world.Get<CompanyName>(owner).Name;
        if (world.Has<Household>(owner))
            return HeadName(world, owner);
        return "Municipality";
    }

    internal static string OwnerType(World world, Entity owner)
    {
        if (owner == Entity.Null || !world.IsAlive(owner))
            return "Municipality";
        if (world.Has<CompanyName>(owner))
            return "Company";
        if (world.Has<Household>(owner))
            return "Household";
        return "Municipality";
    }

    internal static ulong GetNetworkId(World world, Entity entity)
    {
        if (entity.Equals(Entity.Null))
            return 0UL;

        return world.IsAlive(entity) && world.Has<NetworkId>(entity)
            ? world.Get<NetworkId>(entity).Value
            : 0UL;
    }

    private readonly record struct OfficeRecord(
        Entity Entity,
        ulong NetworkId,
        string Name,
        ulong CompanyNetworkId,
        int Capacity,
        int SeatsUsed,
        Money OperatingCost,
        bool IsClosed);

    private readonly record struct EmployeeRecord(
        ulong GenosNetworkId,
        ulong CompanyNetworkId,
        Entity Office,
        string Position,
        Money Salary);

    private readonly record struct PostingRecord(
        Entity Entity,
        ulong NetworkId,
        string Position,
        ulong CompanyNetworkId,
        Entity Office,
        Money Salary,
        string Requirements,
        int OpenSeats,
        int TotalSeats,
        long PostedAtTick,
        bool IsClosed);

    private readonly record struct ApplicationRecord(
        ulong ApplicantNetworkId,
        Entity JobPosting,
        ulong CompanyNetworkId,
        string Position,
        string Status,
        float MatchScore,
        DateTime ApplicationDate);

    private static double ElapsedMilliseconds(long startTimestamp)
    {
        return Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
    }


    public void Dispose()
    {
        Shutdown();
    }

    public PersistedWorldState CaptureState(NetworkIdRegistry networkIds)
    {
        // Synchronous, single-lock capture for callers that need the whole state at one
        // instant (world creation, shutdown, the admin endpoint). The periodic save uses
        // the incremental path instead, so a save never holds the world lock this long.
        using (WriteLock())
        {
            if (world == null || economy == null)
                throw new InvalidOperationException("Simulation is not running");

            var capture = new WorldSnapshotCapture.IncrementalSnapshot(this, world, networkIds, int.MaxValue, null, null);
            capture.Step();
            return capture.ToResult().State!;
        }
    }



    /// <summary>
    /// Rebuilds the world from a save.
    ///
    /// <para>
    /// <paramref name="plane"/> is the world's tile plane, already resolved from storage, digested and
    /// dimension-checked by <c>MapPlaneCodec.Resolve</c> (P1). Handing it to the restore's own
    /// <see cref="Initialize"/> is what makes boot a decode instead of a re-render: the same
    /// <c>BulkTileGenerator</c> run that costs 265.5 s becomes one array fill. A null plane means the save
    /// has no world (or a caller that has not resolved one), which restores exactly as it did before.
    /// </para>
    /// </summary>
    public void Restore(
        PersistedWorldState state,
        LoadedEntityState entities,
        NetworkIdRegistry networkIds,
        TileFlags[]? plane = null)
    {
        // The world is marked running half-way through the restore (Initialize sets it), so a
        // tick arriving after that point would queue for the write lock the restore is holding
        // for the rest of the rebuild, logged as a tick overrun with hundreds of dropped
        // catch-up ticks. The flag keeps the loop idle until the world is whole.
        //
        // What is held that long is the plane rebuild: at the product extent (16 000²) it is
        // ONE <see cref="BulkTileGenerator"/> run — 63 full-width bands of 256 rows with a
        // 6-row overlap, ~16.5 CPU-seconds per band, 6 bands in flight (the 1 GiB band budget
        // over ~172 MB per band, below the core count), so ~1 030 CPU-seconds and 3-5 minutes
        // of wall clock on the box this was measured on, plus a ~256 MB plane (~2.4 GB RSS
        // with the band working sets). Measured on a restored tick-32690 product world
        // (2026-12-05): 288 s from the "Restoring simulation from snapshot" line to "Now
        // listening on". It used to be 488 s, because the world was built twice: see
        // RestoreCore.
        restoring = true;
        bootPlane = plane;
        try
        {
            RestoreCore(state, entities, networkIds);
        }
        finally
        {
            bootPlane = null;
            restoring = false;
        }
    }

    /// <summary>
    /// Whether the save carries a world at all. The canonical signature is the "a world exists"
    /// signal: pre-v17 snapshots populated it from their tile-derived generator, and a save written
    /// before any world was created carries neither it nor an extent.
    /// </summary>
    private static bool HasPersistedWorld(PersistedWorldState state) =>
        !string.IsNullOrWhiteSpace(state.Map.CanonicalSignature) &&
        state.Map.Width > 0 &&
        state.Map.Height > 0;

    private void RestoreCore(PersistedWorldState state, LoadedEntityState entities, NetworkIdRegistry networkIds)
    {
        // Read and validate the saved world's spec BEFORE building anything. The read is cheap
        // (the save carries a spec, not tiles) and it is where a save from another generator is
        // refused; generating first and validating afterwards put a whole plane rebuild in front
        // of the refusal, and then a second one behind it.
        var plan = HasPersistedWorld(state) ? PersistedMapCodec.Read(state.Map) : null;

        // The world Initialize builds is the world being restored, not a placeholder it is
        // about to throw away. Handing the engine the saved spec makes the restore rebuild use the
        // saved world's own parameters — the same BulkTileGenerator, band geometry and overlap as
        // creation, or, since P1, the stored plane the caller decoded and handed in as bootPlane,
        // which skips that run entirely. Generating a Default world here first and regenerating it
        // from the spec afterwards is what made a restore cost two 63-band runs (~7 min 24 s
        // measured) against creation's one (~217 s).
        if (plan is not null)
        {
            MapOptions = plan.Options;
            MapGenerationOptions = plan.Generation;
        }

        using (WriteLock())
        {
            if (isRunning)
                throw new InvalidOperationException("Simulation is already running. Stop it before restoring.");

            // One refusal, one message: the schema check names both versions and the operator's
            // action wherever a stale save is met (the store refuses it before this point).
            if (state.SchemaVersion != PersistedWorldState.CurrentSchemaVersion)
                throw new SnapshotSchemaVersionException(state.SchemaVersion);

            // The save's plane pointer becomes this world's pointer, so every capture from now on
            // references the stored plane this boot decoded instead of re-encoding one (P1).
            currentMapPlane = plan is null ? null : state.Map.Plane;

            RandomSeed = state.RandomSeed == 0 ? 1 : state.RandomSeed;
            Initialize(
                state.EconomyOptions,
                state.HousingOptions,
                state.GeneticsOptions,
                state.RelationshipOptions,
                state.ReproductionOptions,
                state.FamilyHousingPolicy,
                state.InheritanceOptions,
                state.GuardianshipOptions);
            // The rebuild itself is WorldRestore's: one collaborator, called with the world lock
            // already held (Initialize has just built the world from the saved spec). The entity rows
            // come from the loader's documents, not from the save (P2).
            worldRestore.Restore(state, entities, networkIds, plan);
        }
    }



}
/// <summary>Why an operator placement did or did not happen (GLF-88).</summary>
public enum AdminPlaceGenosOutcome
{
    Moved = 1,
    WorldNotReady = 2,
    GenosNotFound = 3,
    Dead = 4,
    OutsideWorld = 5,
    NotWalkable = 6
}

/// <summary>A placement's outcome and, when it happened, the position the genos now holds.</summary>
public sealed record AdminPlaceGenosResult(
    AdminPlaceGenosOutcome Outcome,
    Genelife.Api.DTOs.AdminPlaceGenosStatus? Position);
