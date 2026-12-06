using Genelife.Api.Auth;
using Genelife.Api.Commands;
using Genelife.Api.Hosting;
using Genelife.Api.Hubs;
using Genelife.Api.Persistence;
using Genelife.Api.Services;
using Genelife.Api.Endpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.SignalR;
using Marten;

var builder = WebApplication.CreateBuilder(args);

DotEnv.Load(builder.Configuration, builder.Environment.ContentRootPath);

builder.AddServiceDefaults();

const string AdminUiCorsPolicy = "AdminUi";

builder.Services.AddCors(options =>
{
    options.AddPolicy(AdminUiCorsPolicy, policy =>
    {
        var allowedOrigins = builder.Configuration
            .GetSection("Cors:AllowedOrigins")
            .Get<string[]>();

        if (allowedOrigins is { Length: > 0 })
        {
            policy.WithOrigins(allowedOrigins)
                .AllowAnyHeader()
                .AllowAnyMethod()
                .AllowCredentials();
        }
    });
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

builder.Services.Configure<Genelife.SimulationClockOptions>(
    builder.Configuration.GetSection("Simulation:Clock"));
builder.Services.AddSingleton(provider =>
    new Genelife.SimulationClock(
        provider.GetRequiredService<IOptions<Genelife.SimulationClockOptions>>().Value));

// Legacy guard: durations are expressed in clock units now ("1 month", "250ms",
// "07:00"). An old "...Ticks" key would be silently ignored by the binder and the
// default would apply, so fail loudly instead. The Simulation:Clock section is the
// clock definition and keeps its TicksPer* keys.
foreach (var sectionName in new[] { "SocialGraph", "Venue", "Moderation", "Digest" })
{
    var legacyKeys = builder.Configuration.GetSection(sectionName).GetChildren()
        .Where(child => child.Key.EndsWith("Ticks", StringComparison.Ordinal))
        .Select(child => $"{sectionName}:{child.Key}")
        .ToArray();

    if (legacyKeys.Length > 0)
        throw new InvalidOperationException(
            $"Legacy tick-denominated config key(s): {string.Join(", ", legacyKeys)}. " +
            "Durations are expressed in clock units now (e.g. \"1 month\", \"250ms\", \"07:00\"); rename the key(s).");
}
builder.Services.AddSingleton<SimulationEngine>(provider =>
{
    var engine = ActivatorUtilities.CreateInstance<SimulationEngine>(provider);
    engine.ClockOptions = provider.GetRequiredService<IOptions<Genelife.SimulationClockOptions>>().Value;

    // The world a start creates. It is the product's default world extent
    // (MapOptions.Default) and NOT the engine's 256x256 pre-creation
    // scaffold: a world is its map AND its people (t_2f5f2dff), and the scaffold
    // cannot house the default population — ~411 buildings against ~400 lots
    // (GDD 3.3); measured, company headquarters placement fails at 2,000 genoses on
    // the scaffold and succeeds on the default extent. A world spec chosen later by
    // POST /api/map/create replaces this one for the life of the world it creates.
    engine.MapOptions = Genelife.Map.MapOptions.Default;
    // The opt-in that goes with it: building this extent is minutes of CPU, so MapContext.Generate
    // refuses it unless the caller says so. This host says so once, here — it covers the start world,
    // every world POST /api/map/create builds, and a restore, all of which are real worlds.
    engine.AllowProductExtent = true;
    return engine;
});
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<RequestRateLimiter>();
builder.Services.AddSingleton<SimulationManager>();
builder.Services.AddSingleton<SimulationLoop>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<SimulationLoop>());
builder.Services.AddHostedService(provider => provider.GetRequiredService<SimulationManager>());
builder.Services.AddHostedService<SimulationEventWriter>();

builder.Services.AddSingleton<ICommandQueue, CommandQueue>();
builder.Services.AddSingleton<Genelife.Social.SocialPrivacyRegistry>();
builder.Services.Configure<Genelife.Social.SocialGraphOptions>(builder.Configuration.GetSection("SocialGraph"));
builder.Services.Configure<Genelife.Social.VenueOptions>(builder.Configuration.GetSection("Venue"));
builder.Services.Configure<Genelife.Social.SocialRateLimitOptions>(builder.Configuration.GetSection("SocialLimits"));
builder.Services.Configure<Genelife.Social.ModerationOptions>(builder.Configuration.GetSection("Moderation"));
builder.Services.AddSingleton(provider =>
    provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Genelife.Social.VenueOptions>>().Value);
builder.Services.AddSingleton(provider =>
    provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Genelife.Social.SocialRateLimitOptions>>().Value);
builder.Services.AddSingleton(provider =>
    provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Genelife.Social.SocialGraphOptions>>().Value);
builder.Services.AddSingleton<Genelife.Social.ISocialAuditStore>(provider =>
    provider.GetService<Marten.IDocumentStore>() is { } auditDocumentStore
        ? new Genelife.Api.Social.MartenSocialAuditStore(auditDocumentStore)
        : new Genelife.Social.InMemorySocialAuditStore());
builder.Services.AddSingleton<Genelife.Social.SocialGraphService>();
builder.Services.AddSingleton<Genelife.Social.IChatSocialPolicy>(provider =>
    provider.GetRequiredService<Genelife.Social.SocialGraphService>());
builder.Services.AddSingleton<Genelife.Api.Social.PlayerDirectoryService>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.Configure<Genelife.Social.ChatOptions>(builder.Configuration.GetSection(Genelife.Social.ChatOptions.SectionName));
builder.Services.AddSingleton(provider => provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Genelife.Social.ChatOptions>>().Value);
builder.Services.AddSingleton<Genelife.Social.IChatDirectory, Genelife.Api.Social.ChatDirectory>();
builder.Services.AddSingleton<Genelife.Social.IChatStore>(provider =>
    provider.GetService<Marten.IDocumentStore>() is { } documentStore
        ? new Genelife.Api.Social.MartenChatStore(documentStore)
        : new Genelife.Api.Social.InMemoryChatStore());
builder.Services.AddSingleton<Genelife.Social.ChatService>();
builder.Services.AddSingleton(provider =>
    provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Genelife.Social.ModerationOptions>>().Value);
builder.Services.AddSingleton<Genelife.Api.Social.ModerationService>();
builder.Services.AddHostedService<Genelife.Api.Social.ModerationRetentionService>();
builder.Services.AddSingleton<Genelife.Social.EmoteService>();
builder.Services.AddHostedService<Genelife.Api.Social.ChatRetentionService>();
builder.Services.AddSingleton<PlayerCommandService>();
builder.Services.AddSingleton<Genelife.Api.Snapshots.ReplicationTracker>();
builder.Services.AddSingleton<Genelife.Api.Snapshots.ReplicationMetrics>();
builder.Services.AddSingleton<Genelife.Api.Snapshots.ViewportRegistry>();
// The load path (P1b, docs/plans/event-sourced-world-state.md §3.2, §3.4): SimulationManager.StartAsync
// hands the snapshot to this loader, which reads the projection's entity documents, enforces the coverage
// enumeration and returns the state the engine builds the ECS world from.
builder.Services.AddSingleton<WorldRestoreService>();
builder.Services.AddSingleton<Genelife.Api.Persistence.IWorldLoader>(provider =>
    provider.GetRequiredService<WorldRestoreService>());
builder.Services.AddSingleton<WorldSaveService>();
builder.Services.AddSingleton<IWorldPersistence>(provider => provider.GetRequiredService<WorldSaveService>());
// Serialises the whole-map save and the simulation event writer so their
// concurrent upserts of mt_doc_genosdocument cannot deadlock (40P01).
builder.Services.AddSingleton<Genelife.Api.Persistence.IDocumentWriteCoordinator, Genelife.Api.Persistence.DocumentWriteCoordinator>();
builder.Services.AddSingleton<IEventConsumerProbe, MartenEventConsumerProbe>();
builder.Services.AddSingleton<Genelife.Api.Handlers.Push.GenosStatePushHandler>();
builder.Services.AddSingleton<Genelife.Api.Handlers.Push.CompanyStatePushHandler>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<SnapshotBroadcastService>();
builder.Services.AddSingleton<IWorldResetNotifier>(provider => provider.GetRequiredService<SnapshotBroadcastService>());
builder.Services.AddHostedService(provider => provider.GetRequiredService<SnapshotBroadcastService>());

// Town bell digest (GDD ch.08 section 8.5(6)). A read-only, in-memory projection
// over the outbound event channel; the writer fans events out to it. No new
// persistence and no schema change.
builder.Services.Configure<Genelife.Api.Digest.DigestOptions>(
    builder.Configuration.GetSection(Genelife.Api.Digest.DigestOptions.SectionName));
builder.Services.AddSingleton(provider =>
    provider.GetRequiredService<IOptions<Genelife.Api.Digest.DigestOptions>>().Value);
builder.Services.AddSingleton<Genelife.Api.Digest.PlayerDigestScopeResolver>();
builder.Services.AddSingleton<Genelife.Api.Digest.TownBellDigestService>();
builder.Services.AddSingleton<Genelife.Api.Services.ISimulationEventSink>(provider =>
    provider.GetRequiredService<Genelife.Api.Digest.TownBellDigestService>());

// Marten document store. Reads, projections and the event store are the only
// read/write path; there is no snapshot fallback.
var connectionString = builder.Configuration.GetConnectionString("genelife")
    ?? builder.Configuration.GetConnectionString("Postgres")
    ?? "Host=localhost;Port=5432;Database=genelife;Username=genelife;Password=genelife";

var martenSchema = builder.Configuration["Marten:SchemaName"];
builder.Services.AddMarten(opts =>
{
    opts.Connection(connectionString);
    if (!string.IsNullOrWhiteSpace(martenSchema))
        opts.DatabaseSchemaName = martenSchema;
    opts.DisableNpgsqlLogging = true;
    opts.AutoCreateSchemaObjects = JasperFx.AutoCreate.CreateOrUpdate;
    opts.Schema.For<Genelife.Api.Models.GenosDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.GenosDocument>().Index(x => x.NetworkId);
    opts.Schema.For<Genelife.Api.Models.CompanyDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.CompanyDocument>().Index(x => x.NetworkId);
    // P1g: the company family's other documents — an office, a posting, an application and a loan. The first two
    // are keyed by their network id like every other entity document; an application is keyed by the Guid it mints
    // at creation and a loan by its LoanBook id, because neither has a network id of its own. The indexes are the
    // references the loader resolves: an office by its company, a posting by its office, an application by its
    // posting (which is also how a destroyed posting takes its applications' documents with it).
    opts.Schema.For<Genelife.Api.Models.OfficeDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.OfficeDocument>().Index(x => x.NetworkId);
    opts.Schema.For<Genelife.Api.Models.OfficeDocument>().Index(x => x.CompanyNetworkId);
    opts.Schema.For<Genelife.Api.Models.JobPostingDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.JobPostingDocument>().Index(x => x.NetworkId);
    opts.Schema.For<Genelife.Api.Models.JobPostingDocument>().Index(x => x.OfficeNetworkId);
    opts.Schema.For<Genelife.Api.Models.JobApplicationDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.JobApplicationDocument>().Index(x => x.PostingNetworkId);
    opts.Schema.For<Genelife.Api.Models.JobApplicationDocument>().Index(x => x.ApplicantNetworkId);
    opts.Schema.For<Genelife.Api.Models.LoanDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.LoanDocument>().Index(x => x.CompanyNetworkId);
    opts.Schema.For<Genelife.Api.Models.MapDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.BuildingDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.BuildingDocument>().Index(x => x.NetworkId);
    opts.Schema.For<Genelife.Api.Models.FamilyDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.FamilyDocument>().Index(x => x.GenosNetworkId);
    opts.Schema.For<Genelife.Api.Models.RelationshipDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.RelationshipDocument>().Index(x => x.RelationshipNetworkId);
    opts.Schema.For<Genelife.Api.Models.PregnancyDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.PregnancyDocument>().Index(x => x.PregnancyNetworkId);
    opts.Schema.For<Genelife.Api.Models.ChildDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.ChildDocument>().Index(x => x.ChildNetworkId);
    opts.Schema.For<Genelife.Api.Models.HouseholdCompositionDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.HouseholdCompositionDocument>().Index(x => x.HouseholdNetworkId);
    opts.Schema.For<Genelife.Api.Models.HouseholdDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.HouseholdDocument>().Index(x => x.NetworkId);
    // P1e: the housing family's own documents — a property, its units, and the meter each household carries.
    opts.Schema.For<Genelife.Api.Models.PropertyDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.PropertyDocument>().Index(x => x.NetworkId);
    opts.Schema.For<Genelife.Api.Models.HousingUnitDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.HousingUnitDocument>().Index(x => x.NetworkId);
    opts.Schema.For<Genelife.Api.Models.HousingUnitDocument>().Index(x => x.PropertyNetworkId);
    // A meter has no network id of its own: HouseholdMeter is a component of the household entity, so the
    // household's network id is the document's identity.
    opts.Schema.For<Genelife.Api.Models.HouseholdMeterDocument>().Identity(x => x.HouseholdNetworkId);
    // P1f: the player-keyed social family. A friend request is keyed by its own id (the client answers with it)
    // and a restriction by the moderation action id a reversal names; the per-player edges and privacy settings
    // ride on the PlayerDocument, whose identity is already the player id.
    opts.Schema.For<Genelife.Api.Models.SocialRequestDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.SocialRequestDocument>().Index(x => x.FromPlayerId);
    opts.Schema.For<Genelife.Api.Models.SocialRequestDocument>().Index(x => x.ToPlayerId);
    opts.Schema.For<Genelife.Api.Models.SocialRestrictionDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.SocialRestrictionDocument>().Index(x => x.PlayerId);
    opts.Schema.For<Genelife.Api.Models.EstateDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.EstateDocument>().Index(x => x.DeceasedNetworkId);
    // P1n: the rest of the family — a trust keyed by its own network id, a state-care placement keyed by the child it
    // belongs to (the component is the child's and has no id of its own), and a family invitation keyed by the Guid the
    // world mints and the client answers with.
    opts.Schema.For<Genelife.Api.Models.TrustDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.TrustDocument>().Index(x => x.TrustNetworkId);
    opts.Schema.For<Genelife.Api.Models.TrustDocument>().Index(x => x.BeneficiaryNetworkId);
    opts.Schema.For<Genelife.Api.Models.StateCareDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.StateCareDocument>().Index(x => x.ChildNetworkId);
    opts.Schema.For<Genelife.Api.Models.FamilyInvitationDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.FamilyInvitationDocument>().Index(x => x.InvitationNetworkId);
    opts.Schema.For<Genelife.Api.Models.FamilyAdminActionDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.FamilyAdminActionDocument>().Index(x => x.CommandId);
    opts.Schema.For<Genelife.Api.Models.SocialReportDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.SocialReportDocument>().Index(x => x.CreatedTick);
    opts.Schema.For<Genelife.Api.Models.ModerationActionDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.ModerationActionDocument>().Index(x => x.CreatedTick);
    opts.Schema.For<Genelife.Api.Models.ChatMessageDocument>().Identity(x => x.Id);
    opts.Schema.For<Genelife.Api.Models.ChatMessageDocument>().Index(x => x.PlayerId);
    opts.Schema.For<Genelife.Api.Models.ChatMessageDocument>().Index(x => x.ExpiresAt);
    opts.Projections.Add<Genelife.Api.Projections.GenosProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    opts.Projections.Add<Genelife.Api.Projections.CompanyProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    // P1g: the rest of the company family — the offices, postings and applications that hang off a company, and the
    // loans it owes. The company projection above carries the account.
    opts.Projections.Add<Genelife.Api.Projections.OrganisationProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    opts.Projections.Add<Genelife.Api.Projections.LoanProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    opts.Projections.Add<Genelife.Api.Projections.MapProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    opts.Projections.Add<Genelife.Api.Projections.FamilyProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    opts.Projections.Add<Genelife.Api.Projections.RelationshipProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    opts.Projections.Add<Genelife.Api.Projections.PregnancyProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    opts.Projections.Add<Genelife.Api.Projections.ChildProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    opts.Projections.Add<Genelife.Api.Projections.HouseholdCompositionProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    // P1d: the household family's own state — identity, tenancy, arrears, notice ladder, debt and members.
    opts.Projections.Add<Genelife.Api.Projections.HouseholdProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    // P1e: the housing family's own state — properties, their units, and the meter each household carries.
    opts.Projections.Add<Genelife.Api.Projections.HousingProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    opts.Projections.Add<Genelife.Api.Projections.HouseholdMeterProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    // P1f: the player-keyed social family — edges and privacy settings onto the player's document, a request and
    // a restriction onto their own. The relationship family reuses the RelationshipProjection above.
    opts.Projections.Add<Genelife.Api.Projections.SocialRequestProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    opts.Projections.Add<Genelife.Api.Projections.SocialRestrictionProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    opts.Projections.Add<Genelife.Api.Projections.EstateProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    // P1n: the estate family's other documents — a trust (its balance a fold of ledger legs), a state-care placement
    // and a family invitation — plus the player profile, which folds onto the player's own document.
    opts.Projections.Add<Genelife.Api.Projections.TrustProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    opts.Projections.Add<Genelife.Api.Projections.StateCareProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    opts.Projections.Add<Genelife.Api.Projections.FamilyInvitationProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    opts.Projections.Add<Genelife.Api.Projections.PlayerProjection>(JasperFx.Events.Projections.ProjectionLifecycle.Inline);
    // P3's retirement marker (docs/plans/event-sourced-world-state.md §4): the aggregate the compaction pass
    // folds a retired stream into. Registered Live — it is a fold, not a projection: it writes no document and
    // subscribes to nothing, and Marten skips schema generation for its aggregate, so it costs no table. It
    // exists because CompactStreamAsync<T> needs a registered aggregation and refuses to delete events it
    // cannot fold.
    opts.Projections.Register(
        new Genelife.Api.Projections.StreamRetirementProjection(),
        JasperFx.Events.Projections.ProjectionLifecycle.Live);
})
    .UseLightweightSessions();

// The world snapshot is a table in that same database (P0, docs/plans/event-sourced-world-state.md
// §3.5): `snapshots` beside the document tables, in Marten's schema, nothing on the filesystem.
// Retention (P4): every save keeps the newest Persistence:Snapshots:Keep rows — 5 by default — and prunes
// the rest in its own transaction, so the table is 5 x one capture rather than ~18 MB/hour of them.
builder.Services.Configure<SnapshotRetentionOptions>(
    builder.Configuration.GetSection(SnapshotRetentionOptions.SectionName));
builder.Services.AddSingleton<ISnapshotStore>(provider => new PostgresSnapshotStore(
    provider.GetRequiredService<IDocumentStore>(),
    connectionString,
    provider.GetRequiredService<IOptions<SnapshotRetentionOptions>>().Value,
    provider.GetRequiredService<ILogger<PostgresSnapshotStore>>()));

// The world's tile plane is the other table in that database (P1, docs/plans/event-sourced-world-state.md
// §3.2 and §5): `map_planes`, one row per world identity, beside `snapshots`. It is written when the ground
// is created or changes and read only at boot, where the loader decodes it instead of generating the plane
// — generation was 265.5 s of a 3 m 59 s boot. Retention (P4): every world identity used to leave a full
// ~10-20 MB plane behind that nothing read again; each plane write now keeps the newest
// Persistence:MapPlanes:Keep rows (2 by default) and prunes the rest in its own transaction, never the plane
// the newest save points at. 0 keeps every plane.
builder.Services.Configure<MapPlaneRetentionOptions>(
    builder.Configuration.GetSection(MapPlaneRetentionOptions.SectionName));
builder.Services.AddSingleton<IMapPlaneStore>(provider => new PostgresMapPlaneStore(
    provider.GetRequiredService<IDocumentStore>(),
    connectionString,
    provider.GetRequiredService<IOptions<MapPlaneRetentionOptions>>().Value,
    provider.GetRequiredService<ILogger<PostgresMapPlaneStore>>()));

// The world store's reset (docs/plans/event-sourced-world-state.md §5.1): the ONE explicit action that drops
// and re-provisions every document, every event and every table of this store. Two callers only —
// `--reset-world-store` (an operator command that works when boot refuses and the API is not running) and
// SimulationManager.CreateMap (the confirmed admin "create world"). Marten's schema goes through Marten's own
// clean/schema surface; `snapshots` and `map_planes` go through the stores that own their DDL. A load that
// fails still only REFUSES — nothing resets a store because a load failed.
builder.Services.AddSingleton<Genelife.Api.Persistence.IWorldStoreReset>(provider => new Genelife.Api.Persistence.WorldStoreResetService(
    provider.GetRequiredService<IDocumentStore>(),
    provider.GetRequiredService<ISnapshotStore>(),
    provider.GetService<IMapPlaneStore>(),
    provider.GetRequiredService<Genelife.Api.Persistence.IDocumentWriteCoordinator>(),
    provider.GetRequiredService<ILogger<Genelife.Api.Persistence.WorldStoreResetService>>()));

// Stream compaction (P3, docs/plans/event-sourced-world-state.md §4): once per in-game month, at the
// month boundary and off the tick thread, retire the events a projection document already holds. The
// document is the snapshot, so the pass retires a stream through Marten's own compaction API —
// CompactStreamAsync<StreamRetirement> folds the covered events into one marker, deletes them and stamps the
// stream's compaction watermark in the same unit of work — and reads what it needs from the stream-state
// query. No statement of ours touches mt_events, mt_streams or mt_doc_*: that is Marten's schema, and it
// moves between versions. A stream with no document is retired by the same call once the pass can prove that
// nothing appends to it (§4.0a: the 54 pre-P1b per-type streams, and an entity's stream after the terminal
// fact deleted its document), within a per-pass budget; the one thing it refuses is a document-less stream
// that is still receiving events. Its pass line is the alarm that replaces P0c's growth guard.
builder.Services.AddSingleton<Genelife.Api.Services.StreamCompactionHealth>();
builder.Services.AddHostedService(provider => new Genelife.Api.Services.StreamCompactionService(
    provider.GetRequiredService<SimulationEngine>(),
    provider.GetRequiredService<IDocumentStore>(),
    provider.GetRequiredService<Genelife.Api.Services.StreamCompactionHealth>(),
    provider.GetRequiredService<ILogger<Genelife.Api.Services.StreamCompactionService>>()));

// Wolverine with in-memory transport. All HTTP endpoints go through Wolverine
// and all commands are drained from the Wolverine-backed command queue.
builder.Host.UseWolverine(opts =>
{
    opts.Discovery.IncludeAssembly(typeof(Program).Assembly);
    opts.Discovery.IncludeAssembly(typeof(Genelife.Messages.Commands.CreateGenos).Assembly);
    opts.Durability.Mode = Wolverine.DurabilityMode.ServerlessWithOutbox;
});
builder.Services.AddWolverineHttp();

// Authentication and authorization.
builder.Services.AddOptions<JwtOptions>()
    .Bind(builder.Configuration.GetSection(JwtOptions.SectionName));
builder.Services.AddSingleton<JwtSigningKeyProvider>();
builder.Services.AddSingleton<JwtTokenService>();
builder.Services.AddSingleton<IConnectionRegistry, ConnectionRegistry>();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer();

builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<JwtSigningKeyProvider, IOptions<JwtOptions>>((options, keyProvider, jwtOptions) =>
    {
        var jwt = jwtOptions.Value;

        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwt.Issuer,
            ValidateAudience = true,
            ValidAudience = jwt.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = keyProvider.Key,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30),
            NameClaimType = AuthClaimTypes.PlayerId,
            RoleClaimType = AuthClaimTypes.Role
        };

        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var accessToken = context.Request.Query["access_token"];
                var path = context.HttpContext.Request.Path;

                if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs"))
                    context.Token = accessToken;

                return Task.CompletedTask;
            },
            OnChallenge = async context =>
            {
                if (context.Response.HasStarted)
                    return;

                context.HandleResponse();
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = "Bearer";
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "unauthorized",
                    message = "Authentication is required."
                });
            },
            OnForbidden = async context =>
            {
                if (context.Response.HasStarted)
                    return;

                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "forbidden",
                    message = "You do not have permission to perform this action."
                });
            }
        };
    });

builder.Services.AddAuthorization(options =>
{
    // Every endpoint requires an authenticated player unless it opts out
    // (for example, the token endpoint with AllowAnonymous).
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();

    options.AddPolicy(AuthPolicies.Player, policy => policy
        .RequireAuthenticatedUser()
        .RequireRole(AuthRoles.Player, AuthRoles.Admin));

    options.AddPolicy(AuthPolicies.Admin, policy => policy
        .RequireAuthenticatedUser()
        .RequireRole(AuthRoles.Admin));
});

builder.Services.AddSignalR(options =>
{
    options.MaximumReceiveMessageSize = 8 * 1024;
    options.EnableDetailedErrors = builder.Environment.IsDevelopment();
});

var app = builder.Build();

// The explicit, out-of-band world reset (docs/plans/event-sourced-world-state.md §5.1). An operator runs
//   dotnet run --project Genelife.API -- --reset-world-store
// to drop and re-provision the whole world store and exit. It is deliberately a command rather than a
// request: the load refusals that make a reset necessary (a plane that cannot be verified, a snapshot at
// another schema, a component a load cannot produce) leave the host refusing to start, so the reset has to
// work with no API running. Nothing else calls it from here; the other caller is the confirmed admin
// create-world, and no load path ever reaches the reset.
if (args.Contains("--reset-world-store"))
{
    app.Logger.LogWarning(
        "--reset-world-store: the world store will be dropped and re-provisioned, then this process exits");

    await app.Services.GetRequiredService<Genelife.Api.Persistence.IWorldStoreReset>().ResetAsync();

    app.Logger.LogWarning("--reset-world-store: reset complete; start the API to boot the (empty) store");
    return;
}

app.UseSwagger();
app.UseSwaggerUI();

if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

app.UseCors(AdminUiCorsPolicy);
app.UseAuthentication();
app.UseAuthorization();

// An unparseable query value must be a 400, not a silently-defaulted 200.
// Under the Wolverine 6.x default, '?take=abc' on an 'int take = 200'
// parameter runs the endpoint with take = 200 and logs nothing, so a caller
// that mistypes a query value gets a 200 with a default-bound result. MVC and
// minimal APIs answer 400 with ProblemDetails, and Wolverine 7 makes that the
// default, so set it explicitly here to match them and stop the startup
// warning (GH-3372 / GH-3398). The option lives on WolverineHttpOptions and is
// transferred to the HttpGraph before endpoint discovery, so it must be set
// through this MapWolverineEndpoints overload rather than via DI options.
app.MapWolverineEndpoints(http => http.RejectUnparseableQueryValues = true);

app.MapHub<WorldHub>("/hubs/world");

app.MapDefaultEndpoints();

// Apply the Marten schema (documents, event store, inline projections) eagerly,
// off the tick path. Left lazy, the first write from the simulation writer takes
// Weasel's schema-migration lock (Weasel.Core.Migrations.TimedLock, 5s timeout)
// on a writer thread; applying here means every runtime storage check finds the
// schema already in place. Best-effort: if the store is unreachable the app still
// starts and the loop keeps ticking, dropping writes with a warning.
{
    var martenStore = (Marten.IDocumentStore?)app.Services.GetService(typeof(Marten.IDocumentStore));
    if (martenStore is not null)
    {
        try
        {
            await martenStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
            app.Logger.LogInformation("Marten schema applied eagerly at startup");
        }
        catch (Exception ex)
        {
            app.Logger.LogWarning(ex, "Eager Marten schema application failed; a runtime write may trigger a lazy schema check");
        }
    }
}

app.Run();

public partial class Program { }
