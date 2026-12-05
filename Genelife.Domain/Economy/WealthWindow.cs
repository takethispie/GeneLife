using Arch.Core;

namespace Genelife.Economy;

/// <summary>
/// A windowed view of household wealth (GLF-67).
///
/// <para><b>Why a window and not an instant.</b> Rent posts daily and wages post at shift end, so an
/// instantaneous wallet sample measures the payment calendar: at the year-end tick a household may have just
/// paid rent and not yet been paid, and the "Gini" of that instant says more about the hour than about the
/// town. This accumulates each life's (wallet + savings) over a survey window and reports the <b>mean balance
/// per life across the window</b> — a distribution that cannot be moved by which tick it is read at.</para>
///
/// <para>Sampling: once per in-game day, so a one-year window holds up to <c>DaysPerMonth × 12</c> points
/// per living life. A life seen for fewer samples contributes its own mean; a life with no samples in the
/// window is not counted at all (it did not live through it).</para>
/// </summary>
public sealed class WealthWindow
{
    private readonly Dictionary<Entity, (long Sum, int Count)> samples = new();

    public int Samples { get; private set; }

    public void Sample(World world)
    {
        Samples++;
        world.Query(in new QueryDescription().WithAll<Components.Gen.Alive>()
                .WithNone<Components.Gen.Dead>(),
            (Entity entity) =>
            {
                var cents = 0L;
                if (world.Has<Components.Gen.Wallet>(entity))
                    cents += world.Get<Components.Gen.Wallet>(entity).Balance.Cents;
                if (world.Has<Components.Finance.SavingsAccount>(entity))
                    cents += world.Get<Components.Finance.SavingsAccount>(entity).Balance.Cents;
                var current = samples.TryGetValue(entity, out var value) ? value : (0L, 0);
                samples[entity] = (current.Item1 + cents, current.Item2 + 1);
            });
    }

    /// <summary>Per-life mean balance over the window — the input to the Gini.</summary>
    public List<long> MeansInCents() =>
        samples.Values.Select(value => value.Count == 0 ? 0L : value.Sum / value.Count).ToList();

    public void Reset()
    {
        samples.Clear();
        Samples = 0;
    }
}
