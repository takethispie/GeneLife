using System.Text.Json;
using Genelife.Api.Commands;
using Genelife.Api.DTOs;
using Genelife.Api.Persistence;
using Genelife.Api.Services;
using Genelife.Map;

namespace Genelife.UnitTests.Map;

/// <summary>
/// Pins the per-building floor count (card t_059c0c14): the derivation is a display fact read off
/// kind + footprint + capacity, it is one storey for a freshly placed building, it stacks when the
/// floor plate cannot hold the programme, and it rides <c>MapBuildingStatus</c> as an optional
/// <c>floors</c> key that an older server may omit.
/// </summary>
public class BuildingFloorsTests
{
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    // ---------------------------------------------------------------- the mapper (kind -> floors)

    /// <summary>
    /// A footprint is sized by <see cref="BuildingFootprints"/> to hold the whole programme on one
    /// storey, so every kind placed at its generated footprint is one storey.
    /// </summary>
    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(BuildingKind.Residential, 30)]
    [InlineData(BuildingKind.Civic, 6)]
    [InlineData(BuildingKind.Office, 20)]
    [InlineData(BuildingKind.School, 100)]
    public void A_freshly_placed_building_is_one_storey(BuildingKind kind, int places)
    {
        var footprint = kind switch
        {
            BuildingKind.Office => BuildingFootprints.ForOffice(places),
            BuildingKind.School => BuildingFootprints.ForSchool(places),
            _ => BuildingFootprints.ForProperty(places, isShelter: kind == BuildingKind.Civic)
        };

        Assert.Equal(1, BuildingFloors.For(kind, footprint, places));
    }

    /// <summary>
    /// Growth past the floor plate stacks storeys instead of widening the building: a 6x4 residential
    /// plate holds three units (3 tiles above the 9-tile lobby, one place per 5 tiles), the fourth
    /// unit moves the building to two storeys.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_floor_plate_stacks_extra_storeys_when_it_cannot_hold_the_places()
    {
        var plate = new Footprint(6, 4); // 24 tiles, minus the 9-tile lobby = 15 = 3 places

        Assert.Equal(1, BuildingFloors.For(BuildingKind.Residential, plate, 3));
        Assert.Equal(2, BuildingFloors.For(BuildingKind.Residential, plate, 4));
        Assert.Equal(2, BuildingFloors.For(BuildingKind.Residential, plate, 6));
        Assert.Equal(3, BuildingFloors.For(BuildingKind.Residential, plate, 7));
    }

    /// <summary>
    /// A school whose programme exceeds the largest footprint the generator may place (the 23x23
    /// clamp in <see cref="BuildingFootprints.MaxDimension"/>) spills onto a second storey.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_clamped_school_footprint_is_two_storeys()
    {
        var footprint = BuildingFootprints.ForSchool(115);

        Assert.Equal(BuildingFootprints.MaxDimension, footprint.Width);
        Assert.Equal(BuildingFootprints.MaxDimension, footprint.Height);
        Assert.Equal(2, BuildingFloors.For(BuildingKind.School, footprint, 115));
    }

    /// <summary>Defensive inputs still publish a floor count, never 0 and never a negative.</summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Empty_inputs_still_yield_one_storey()
    {
        Assert.Equal(1, BuildingFloors.For(BuildingKind.Residential, new Footprint(0, 0), 0));
        Assert.Equal(1, BuildingFloors.For(BuildingKind.Residential, new Footprint(5, 4), 0));
    }

    // ------------------------------------------------------------ the projection (fresh world)

    /// <summary>
    /// The acceptance bound: the whole building index of a freshly generated world carries a
    /// non-null integer floor count of at least one for every placed building.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task Every_building_of_a_fresh_world_publishes_a_floor_count()
    {
        using var manager = await FreshWorldAsync(seed: 21, population: 40);

        var buildings = manager.GetMapStatus().BuildingList;

        Assert.NotEmpty(buildings);
        Assert.All(buildings, building =>
            Assert.True(
                building.Floors is >= 1,
                $"building {building.NetworkId} ({building.Kind}) published floors={building.Floors?.ToString() ?? "null"}"));
    }

    /// <summary>
    /// The single-id read (what the client's detail fetch uses) publishes the same count the whole
    /// index does.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task A_single_building_read_publishes_the_same_floor_count()
    {
        using var manager = await FreshWorldAsync(seed: 22, population: 40);
        var expected = manager.GetMapStatus().BuildingList.ToDictionary(
            building => building.NetworkId, building => building.Floors);

        foreach (var id in expected.Keys)
        {
            var detail = manager.GetMapBuilding(id);
            Assert.NotNull(detail);
            Assert.Equal(expected[id], detail!.Floors);
        }
    }

    /// <summary>Same seed, same world, same storey count: the derivation holds no hidden state.</summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task Floor_counts_are_stable_across_two_generations_of_the_same_seed()
    {
        using var first = await FreshWorldAsync(seed: 23, population: 40);
        using var second = await FreshWorldAsync(seed: 23, population: 40);

        static Dictionary<ulong, int?> Counts(SimulationManager manager) =>
            manager.GetMapStatus().BuildingList.ToDictionary(building => building.NetworkId, building => building.Floors);

        var a = Counts(first);
        var b = Counts(second);

        Assert.NotEmpty(a);
        Assert.Equal(a.Count, b.Count);
        Assert.All(a, pair =>
        {
            Assert.True(b.TryGetValue(pair.Key, out var other), $"building {pair.Key} was not regenerated");
            Assert.Equal(pair.Value, other);
        });
        Assert.All(a.Values, floors => Assert.True(floors is >= 1));
    }

    // ------------------------------------------------------------------- the wire (older server)

    /// <summary>
    /// An older server omits <c>floors</c>; the client's <c>BuildingDetailStore</c> then reads null
    /// and reports "no floor data" instead of the building having zero storeys.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_payload_without_floors_deserialises_as_null()
    {
        const string older =
            """{"networkId":42,"kind":"Residential","name":"House","district":"Central","x":1,"y":2,"width":5,"height":4,"entryX":5,"entryY":2,"ownerNetworkId":null,"revision":1}""";

        var payload = JsonSerializer.Deserialize<MapBuildingStatus>(older, WireJson);

        Assert.NotNull(payload);
        Assert.Null(payload!.Floors);
    }

    /// <summary>The key on the wire is exactly <c>floors</c> — the name the client already reads.</summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_published_key_is_floors()
    {
        var json = JsonSerializer.Serialize(
            new MapBuildingStatus { NetworkId = 7, Kind = "Office", Floors = 3 },
            WireJson);

        using var document = JsonDocument.Parse(json);
        Assert.Equal(3, document.RootElement.GetProperty("floors").GetInt32());

        var roundTrip = JsonSerializer.Deserialize<MapBuildingStatus>(json, WireJson);
        Assert.Equal(3, roundTrip!.Floors);
    }

    // ---------------------------------------------------------------------------------- fixtures

    private static async Task<SimulationManager> FreshWorldAsync(int seed, int population)
    {
        var manager = new SimulationManager(new SimulationEngine(), new InMemorySnapshotStore());
        manager.StartSimulation();
        await manager.CreateMap(
            new CreateMapRequest(seed, 128, 128, population, seed, null, null, true),
            Array.Empty<string>(),
            "test");
        return manager;
    }

    private sealed class InMemorySnapshotStore : ISnapshotStore
    {
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Save(PersistedWorldState state) { }
        public PersistedWorldState? LoadLatest() => null;
        public void Clear() { }

        public Task DropAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
