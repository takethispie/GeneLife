using System.Text.Json;
using Genelife.Api.Commands;
using Genelife.Api.Services;
using Genelife.Map;

namespace Genelife.UnitTests.Players;

/// <summary>
/// GLF-94: <b>the body the catalogue publishes is the body the server accepts.</b> The gate pressed the
/// row the dial ordered and the server answered <c>not_available</c> ("That item is not in the pantry.")
/// while the same catalogue, for the same life and tick, published
/// <c>{"catalogItemId":"bread","quantity":1}</c> with <c>available=true</c>.
///
/// <para>So these tests go through the <b>whole wire</b>: read the catalogue the engine actually pushes,
/// take the <c>targetPayload</c> out of the entry, enqueue exactly that as a <c>PlayerActionIntent</c>, tick,
/// and read the command result. No derivation is re-tested in isolation — a unit test over the derivation is
/// the shape that let the money leak ship green.</para>
/// </summary>
public sealed class ConsumeItemPublishedBodyTests
{
    private const string PlayerId = "glf94-player";

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void An_available_ConsumeItem_publishes_a_body_that_is_accepted()
    {
        using var world = new Fixture();
        var entry = world.ConsumeItemEntry();

        Assert.True(entry.Available, "a freshly onboarded life with a stocked pantry must be able to eat");
        Assert.NotNull(entry.TargetPayload);

        var result = world.Submit(entry.TargetPayload!.Value);

        Assert.Equal(PlayerCommandStatus.Applied, result.Status);
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void A_body_with_no_item_is_not_blamed_on_the_pantry()
    {
        // The gate's own line: `Rejected not_available (That item is not in the pantry.)`. An empty body
        // names no item at all — that is a malformed request, and saying "not in the pantry" sends the
        // reader to the wrong fact.
        using var world = new Fixture();

        var result = world.Submit(JsonSerializer.SerializeToElement(new { }));

        Assert.Equal(PlayerCommandStatus.Rejected, result.Status);
        Assert.NotEqual(PlayerRefusal.NotAvailable.ToString(), result.Code);
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void An_id_no_catalogue_knows_does_not_blame_the_pantry()
    {
        using var world = new Fixture();

        var result = world.Submit(JsonSerializer.SerializeToElement(new { catalogItemId = "bread-loaf", quantity = 1 }));

        Assert.Equal(PlayerCommandStatus.Rejected, result.Status);
        Assert.Equal("not_available", result.Code);   // the closed code set's wire value
        // The refusal must be about the body, not about a pantry we never looked in.
        Assert.DoesNotContain("pantry", result.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("bread-loaf", result.Message!, StringComparison.Ordinal);
    }

    /// <summary>
    /// The same promise on the PRODUCT world (16,000², 2,500 lives): a fresh life whose pantry was stocked
    /// by the grant eats the body the catalogue published. Scenario category — the fast loop skips it.
    /// </summary>
    [Fact(Timeout = TestTimeouts.Scenario)]
    [Trait("Category", "Scenario")]
    public void An_available_ConsumeItem_is_accepted_on_the_product_world()
    {
        using var world = new Fixture(MapOptions.Default, population: 2500, allowProductExtent: true);
        var entry = world.ConsumeItemEntry();

        Assert.True(entry.Available, "a fresh life on the product world must be able to eat (GLF-92: iff a home was granted)");
        Assert.NotNull(entry.TargetPayload);

        var result = world.Submit(entry.TargetPayload!.Value);
        Assert.Equal(PlayerCommandStatus.Applied, result.Status);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly SimulationEngine engine;
        private readonly TestQueue queue = new();
        private readonly ulong networkId;

        public Fixture(MapOptions? mapOptions = null, int population = 20, bool allowProductExtent = false)
        {
            engine = new SimulationEngine(commandQueue: queue)
            {
                MapOptions = mapOptions ?? MapOptions.Scaffold,
                AllowProductExtent = allowProductExtent
            };
            engine.Initialize();
            engine.GeneratePopulation(population);
            networkId = engine.EnsurePlayerGenos(PlayerId);
        }

        public ActionCatalogueEntry ConsumeItemEntry()
        {
            var catalogue = engine.BuildPlayerActionCatalogue(PlayerId);
            Assert.NotNull(catalogue);
            return catalogue!.Entries.Single(entry => entry.Kind == PlayerActionKind.ConsumeItem);
        }

        public PlayerCommandResult Submit(JsonElement payload)
        {
            var intent = new PlayerActionIntent
            {
                PlayerId = PlayerId,
                GenosNetworkId = networkId,
                Kind = PlayerActionKind.ConsumeItem,
                Payload = payload
            };
            Assert.True(queue.TryEnqueue(intent, out var error), error);
            engine.Tick(1f / 20f);

            var result = engine.GetPlayerCommandResult(intent.CommandId);
            Assert.NotNull(result);
            return result!;
        }

        public void Dispose() => engine.Shutdown();
    }

    private sealed class TestQueue : ICommandQueue
    {
        private readonly List<Intent> pending = new();

        public bool TryEnqueue(Intent intent, out string? error)
        {
            pending.Add(intent);
            error = null;
            return true;
        }

        public int Count => pending.Count;

        public void Drain(Action<Intent> handler)
        {
            foreach (var intent in pending)
                handler(intent);
            pending.Clear();
        }
    }
}
