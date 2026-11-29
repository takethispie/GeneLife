using Arch.Core;
using Genelife.Components.Gen;
using Genelife.Components.Life;
using Genelife.Components.Map;
using Genelife.Map;
using Genelife.Economy;
using Genelife.Family;
using Genelife.Application.Systems;

namespace Genelife.Application.Systems;

/// <summary>
/// Monthly local exposure refresh. Builds a spatial index once, then asks the
/// candidate generator for each adult's small local candidate set.
/// </summary>
/// <remarks>
/// Two eligibility facts shape this pass, and both preserve the produced candidate
/// set exactly:
/// <list type="bullet">
/// <item>a genos whose OWN half of the eligibility rules already fails (minor,
/// too old, partnered, dependent, no traits) can never produce a candidate, so its
/// neighbourhood is never scanned;</item>
/// <item>a candidate that fails its OWN half of the rules is rejected for every
/// genos, so it is dropped from every neighbourhood before any pair evaluation.</item>
/// </list>
/// The per-call buffers (spatial index, per-school rosters, genos list, eligible
/// pool) are retained across calls: this runs once a month for the life of the
/// world, and re-allocating population-sized structures each time was a standing
/// source of gen0/1 churn and of the p99 stalls that churn produces.
/// </remarks>
public sealed class RelationshipExposureSystem : ISimulationSystem
{
    private readonly World world;
    private readonly EconomyContext economy;
    private readonly RelationshipIndex relationships;
    private readonly RelationshipOptions options;
    private readonly RelationshipCache cache;
    private readonly MapOptions mapOptions;
    private readonly CandidateGenerator generator;
    private readonly int cadenceOffset;

    private SpatialIndex? spatial;
    private readonly Dictionary<Entity, List<Entity>> studentsBySchool = new();
    private readonly List<Entity> genoses = new();
    private readonly Dictionary<Entity, PairingPoolEntry> eligiblePool = new();

    public RelationshipExposureSystem(
        World world,
        EconomyContext economy,
        RelationshipIndex relationships,
        RelationshipOptions options,
        RelationshipCache cache,
        MapOptions mapOptions,
        int cadenceOffset = 0)
    {
        this.world = world;
        this.economy = economy;
        this.relationships = relationships;
        this.options = options;
        this.cache = cache;
        this.mapOptions = mapOptions;
        this.cadenceOffset = cadenceOffset;
        generator = new CandidateGenerator(world, economy, relationships, options);
    }

    public string Name => "RelationshipExposure";
    public int Order => 355;
    public Cadence Cadence => new(Math.Max(1, economy.Clock.TicksPerMonth), cadenceOffset);

    void ISimulationSystem.Update(in SimulationContext context) => Update(context.Tick);

    public void Update(long tick)
    {
        options.Validate();

        spatial ??= SpatialIndex.CreateForMap(mapOptions);
        spatial.Clear();
        world.Query(in new QueryDescription().WithAll<Alive, Location>().WithNone<Dead>(),
            (Entity entity, ref Alive _, ref Location location) => spatial.Add(entity, location.Position));

        foreach (var roster in studentsBySchool.Values)
            roster.Clear();
        world.Query(in new QueryDescription().WithAll<Enrollment>().WithNone<Dead>(),
            (Entity entity, ref Enrollment enrollment) =>
            {
                if (!studentsBySchool.TryGetValue(enrollment.School, out var students))
                {
                    students = new List<Entity>();
                    studentsBySchool[enrollment.School] = students;
                }
                students.Add(entity);
            });

        genoses.Clear();
        world.Query(in new QueryDescription().WithAll<Alive, Traits, NetworkId>().WithNone<Dead>(),
            (Entity entity, ref Alive _, ref Traits _, ref NetworkId _) => genoses.Add(entity));
        genoses.Sort((a, b) =>
        {
            var byNetworkId = NetworkIdOf(a).CompareTo(NetworkIdOf(b));
            return byNetworkId != 0 ? byNetworkId : a.Id.CompareTo(b.Id);
        });

        // The pair-independent half of the eligibility rules, projected once for
        // the whole pass. Membership is required of BOTH sides of a pair, so this
        // one projection answers "can this genos produce candidates" and "can this
        // candidate ever be accepted".
        PairingPool.Build(world, relationships, options, genoses, eligiblePool);

        cache.Candidates.Clear();
        cache.Scored.Clear();
        // cache.Rejections is deliberately not repopulated: nothing in the
        // simulation or the API reads it, and retaining every rejected candidate
        // for every eligible genos was the largest allocation in this system.

        foreach (var genos in genoses)
        {
            if (!world.IsAlive(genos) || relationships.HasPartner(genos))
                continue;

            if (!eligiblePool.ContainsKey(genos))
            {
                // This genos fails its own eligibility half, so the candidate set
                // is empty no matter who is nearby: record the empty set without
                // walking the neighbourhood.
                cache.Candidates[genos] = new List<Entity>();
                continue;
            }

            var result = generator.Generate(
                genos,
                spatial,
                studentsBySchool,
                cache,
                tick,
                eligiblePool,
                collectRejections: false);
            cache.Candidates[genos] = result.Candidates.ToList();
        }
    }

    private ulong NetworkIdOf(Entity entity) => PairingPool.NetworkIdOf(world, entity);
}
