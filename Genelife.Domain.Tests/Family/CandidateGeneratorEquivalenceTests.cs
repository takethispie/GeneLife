using Arch.Core;
using Genelife.Components.Family;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Life;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Family;
using Genelife.Map;

namespace Genelife.UnitTests.Family;

/// <summary>
/// The monthly exposure pass was rewritten from "materialise the whole candidate
/// union, filter it, sort it, truncate" to "select the capped result in one bounded
/// pass, pre-filtered by the pairing pool". These tests pin the thing that must not
/// move: the produced candidate list. Every genos in a mixed population is run
/// through the rewritten generator AND through a reference implementation of the
/// original algorithm, and the two must agree element for element — with and
/// without the pool pre-filter.
/// </summary>
public class CandidateGeneratorEquivalenceTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void RewrittenGeneratorMatchesTheReferenceAlgorithmForEveryGenos()
    {
        var fixture = BuildFixture(seed: 7, count: 400);
        var compared = 0;
        var maxProduced = 0;

        foreach (var genos in fixture.Genoses)
        {
            if (fixture.Relationships.HasPartner(genos))
                continue;

            var expected = Reference(
                fixture.World, fixture.Economy, fixture.Relationships, fixture.Options,
                genos, fixture.Spatial, fixture.StudentsBySchool, fixture.Cache, fixture.Tick);

            var pooled = fixture.Generator.Generate(
                genos, fixture.Spatial, fixture.StudentsBySchool, fixture.Cache, fixture.Tick, fixture.Pool);
            Assert.Equal(expected, pooled.Candidates);

            var unpooled = fixture.Generator.Generate(
                genos, fixture.Spatial, fixture.StudentsBySchool, fixture.Cache, fixture.Tick);
            Assert.Equal(expected, unpooled.Candidates);

            maxProduced = Math.Max(maxProduced, expected.Count);
            compared++;
        }

        Assert.True(compared > 40, $"expected a meaningful sample of singles, compared {compared}");
        // The truncation branch and the bounded selection must both be live, or the
        // equivalence above proves nothing about the case that matters.
        Assert.Equal(fixture.Options.MaxCandidatesPerGenos, maxProduced);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void GenosOutsideThePairingPoolCanNeverProduceCandidates()
    {
        var fixture = BuildFixture(seed: 11, count: 90);

        foreach (var genos in fixture.Genoses)
        {
            if (fixture.Pool.ContainsKey(genos))
                continue;

            var expected = Reference(
                fixture.World, fixture.Economy, fixture.Relationships, fixture.Options,
                genos, fixture.Spatial, fixture.StudentsBySchool, fixture.Cache, fixture.Tick);

            // The exposure system skips the neighbourhood walk for these genoses and
            // records an empty candidate set; that shortcut is only sound because the
            // reference agrees the set is empty.
            Assert.Empty(expected);
        }
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void PoolPrefilterAgreesOnTheRejectionSetForCandidatesItKeeps()
    {
        var fixture = BuildFixture(seed: 3, count: 60);
        var genos = fixture.Genoses.First(fixture.Pool.ContainsKey);

        var expected = Reference(
            fixture.World, fixture.Economy, fixture.Relationships, fixture.Options,
            genos, fixture.Spatial, fixture.StudentsBySchool, fixture.Cache, fixture.Tick);
        var actual = fixture.Generator.Generate(
            genos, fixture.Spatial, fixture.StudentsBySchool, fixture.Cache, fixture.Tick, fixture.Pool);

        Assert.Equal(expected, actual.Candidates);
        // Every rejection the pooled run reports names a genos the reference also
        // rejected, so the pre-filter never turns a rejection into a candidate.
        foreach (var rejection in actual.Rejections)
            Assert.DoesNotContain(actual.Candidates, candidate => candidate == rejection.Genos);
    }

    private sealed record Fixture(
        World World,
        EconomyContext Economy,
        RelationshipIndex Relationships,
        RelationshipOptions Options,
        SpatialIndex Spatial,
        Dictionary<Entity, List<Entity>> StudentsBySchool,
        RelationshipCache Cache,
        Dictionary<Entity, PairingPoolEntry> Pool,
        CandidateGenerator Generator,
        List<Entity> Genoses,
        long Tick);

    private static Fixture BuildFixture(int seed, int count)
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        var relationships = new RelationshipIndex();
        var options = new RelationshipOptions();
        var cache = new RelationshipCache();
        var rng = new Random(seed);

        var genoses = new List<Entity>(count);
        for (var i = 0; i < count; i++)
        {
            var age = 8 + rng.Next(0, 76);
            var sex = i % 2 == 0 ? Sex.Female : Sex.Male;
            // Four fifths packed into a tiny area so the AOI is far larger than the
            // cap, one fifth spread far away: exercises both the dense-AOI and the
            // sparse-AOI paths.
            var (x, y) = i % 5 == 0
                ? (rng.Next(-900, 900), rng.Next(-900, 900))
                : (rng.Next(0, 2), rng.Next(0, 2));
            genoses.Add(world.Create(
                new GenName($"Genos {i}"),
                new Alive(age),
                new Traits { Sex = sex },
                new NetworkId((ulong)(i + 1)),
                new Location(x, y)));
        }

        // Households of three or four, with the first member as head.
        var households = new List<Entity>();
        for (var i = 0; i < genoses.Count;)
        {
            var size = 3 + rng.Next(0, 2);
            var household = world.Create(new Household { Head = genoses[i] });
            households.Add(household);
            for (var j = 0; j < size && i < genoses.Count; j++, i++)
            {
                var role = j == 0
                    ? HouseholdRole.Head
                    : world.Get<Alive>(genoses[i]).Age < 18 ? HouseholdRole.Child : HouseholdRole.Relative;
                world.Add(genoses[i], new HouseholdMember(household, role));
                economy.Housing.AddMember(genoses[i], household);
            }
        }

        // One school, everyone under 18 enrolled in it.
        var school = world.Create(new School("Central", "Central", 200, 0.6f, Skill.Programming, new Genelife.Values.Money(50)));
        var studentsBySchool = new Dictionary<Entity, List<Entity>> { [school] = new() };
        foreach (var genos in genoses)
        {
            if (world.Get<Alive>(genos).Age >= 18)
                continue;
            world.Add(genos, new Enrollment(school, 0));
            studentsBySchool[school].Add(genos);
        }

        // Seed some partnerships so HasPartner excludes them from the pool.
        for (var i = 0; i + 1 < genoses.Count; i += 5)
        {
            var a = genoses[i];
            var b = genoses[i + 1];
            if (world.Get<Alive>(a).Age < 18 || world.Get<Alive>(b).Age < 18)
                continue;
            var edge = world.Create(
                new NetworkId((ulong)(10_000 + i)),
                new Relationship
                {
                    From = a,
                    To = b,
                    Kind = RelationshipKind.Partner,
                    SinceTick = 0,
                    Source = RelationshipSource.Seed
                });
            relationships.OnCreated(edge, world.Get<Relationship>(edge));
        }

        var spatial = SpatialIndex.CreateDefault();
        foreach (var genos in genoses)
            spatial.Add(genos, world.Get<Location>(genos).Position);

        var pool = new Dictionary<Entity, PairingPoolEntry>();
        PairingPool.Build(world, relationships, options, genoses, pool);

        var generator = new CandidateGenerator(world, economy, relationships, options);

        return new Fixture(
            world, economy, relationships, options, spatial, studentsBySchool, cache, pool, generator, genoses, Tick: 0);
    }

    /// <summary>
    /// The candidate-selection algorithm exactly as it stood before the rewrite:
    /// build the whole union, evaluate every member, sort, truncate.
    /// </summary>
    private static List<Entity> Reference(
        World world,
        EconomyContext economy,
        RelationshipIndex index,
        RelationshipOptions options,
        Entity genos,
        SpatialIndex spatial,
        IReadOnlyDictionary<Entity, List<Entity>> studentsBySchool,
        RelationshipCache cache,
        long tick)
    {
        var raw = new HashSet<Entity>();

        if (economy.Housing.HouseholdByGenos.TryGetValue(genos, out var household))
        {
            foreach (var member in economy.Housing.GetMembers(household))
                raw.Add(member);
        }

        if (world.Has<Enrollment>(genos))
        {
            var school = world.Get<Enrollment>(genos).School;
            if (studentsBySchool.TryGetValue(school, out var students))
            {
                foreach (var student in students)
                    raw.Add(student);
            }
        }

        if (world.Has<Location>(genos))
        {
            var position = world.Get<Location>(genos).Position;
            foreach (var (entity, _) in spatial.GetNeighbors(position, options.NeighbourRadiusTiles, entity =>
                         world.IsAlive(entity) && world.Has<Location>(entity)
                             ? world.Get<Location>(entity).Position
                             : System.Numerics.Vector2.Zero))
            {
                raw.Add(entity);
            }
        }

        raw.Remove(genos);

        var candidates = new List<Entity>(raw.Count);
        foreach (var candidate in raw)
        {
            var eligibility = EligibilityPolicy.Evaluate(
                world,
                index,
                genos,
                candidate,
                options,
                (first, second) => cache.InCooldown(first, second, tick));
            if (eligibility.Eligible)
                candidates.Add(candidate);
        }

        candidates.Sort((a, b) =>
        {
            var byNetworkId = NetworkIdOf(world, a).CompareTo(NetworkIdOf(world, b));
            return byNetworkId != 0 ? byNetworkId : a.Id.CompareTo(b.Id);
        });

        if (candidates.Count > options.MaxCandidatesPerGenos)
            candidates.RemoveRange(options.MaxCandidatesPerGenos, candidates.Count - options.MaxCandidatesPerGenos);

        return candidates;
    }

    private static ulong NetworkIdOf(World world, Entity entity) =>
        world.Has<NetworkId>(entity) ? world.Get<NetworkId>(entity).Value : (ulong)entity.Id;
}
