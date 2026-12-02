using Arch.Core;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Components.Life;
using Genelife.Enums;

namespace Genelife.Application.Systems;

/// <summary>
/// Feeds the day-scoped action ledger (the ribbon's timeline) by observing <see cref="CurrentAction"/>
/// transitions. It reads the action each tick and records a span when it changes — no new simulation
/// event, no persistence, and no behaviour change: the action systems still own the action.
///
/// <para><b>Why an observer instead of the existing <c>GenosActionStarted</c> events:</b> those records
/// exist but nothing emits them, and emitting one per action change would write per-genos rows into
/// <c>mt_events</c> — the exact regression that removed <c>GenosNeedsChanged</c> (t_e2564c46). The
/// ledger is a read model, so it lives where the other ribbon read models live.</para>
///
/// <para><b>Order 250</b> sits between <see cref="DecisionSystem"/> (200), which starts need actions with
/// their full duration, and <see cref="ActionSystem"/> (300), which decrements it. Observing there means
/// a span's expected end is the action's real duration, not a duration minus one tick.</para>
/// </summary>
public sealed class ActionLedgerSystem : ISimulationSystem
{
    /// <summary>Client-facing action vocabulary, indexed by <see cref="ActionType"/>.</summary>
    private static readonly string[] ActionVocabulary =
    [
        "idle",
        "sleep",
        "shower",
        "eat",
        "toilet",
        "work",
        "study",
    ];

    private readonly World world;
    private readonly GenosActionLedgerStore ledgers;
    private readonly QueryDescription query;
    private readonly HashSet<ulong> seenToday = new();
    private readonly HashSet<ulong> seenThisTick = new();
    private readonly ForEachWithEntity<CurrentAction, NetworkId> observe;

    private long currentDayStart = long.MinValue;
    private long currentTick;
    private int ticksPerSecond;

    public ActionLedgerSystem(World world, GenosActionLedgerStore ledgers)
    {
        this.world = world;
        this.ledgers = ledgers;
        query = new QueryDescription()
            .WithAll<CurrentAction, NetworkId>()
            .WithNone<Dead>();
        observe = (Entity entity, ref CurrentAction action, ref NetworkId networkId) =>
            Observe(networkId.Value, action);
    }

    public string Name => "ActionLedger";
    public int Order => 250;
    public Cadence Cadence => Cadence.EveryTick;

    void ISimulationSystem.Update(in SimulationContext context) => Update(context);

    public void Update(in SimulationContext context)
    {
        var clock = context.Time;
        var ticksPerDay = Math.Max(1, clock.TicksPerDay);
        var dayStart = context.Tick - PositiveModulo(context.Tick, ticksPerDay);

        currentTick = context.Tick;
        ticksPerSecond = Math.Max(1, clock.TicksPerSecond);

        if (dayStart != currentDayStart)
        {
            // Day rollover: forget genoses that did not live through the day just ended, then start
            // collecting today's. The first boundary of a world has nothing to drop.
            if (currentDayStart != long.MinValue)
                ledgers.RetainOnly(seenToday);

            seenToday.Clear();
            currentDayStart = dayStart;
        }

        seenThisTick.Clear();
        world.Query(in query, observe);

        // Anything with a ledger that this tick did NOT see is gone from the world (dead, despawned):
        // no future action of his will ever close a span he left open, so settle it here — the ledger
        // is a tick-scoped read model, not a record that only advances on an action transition.
        ledgers.SettleUnseen(seenThisTick, currentTick, currentDayStart);
    }

    private void Observe(ulong networkId, in CurrentAction action)
    {
        if (networkId == 0)
            return;

        seenToday.Add(networkId);
        seenThisTick.Add(networkId);

        // DecisionSystem starts a need action with its full duration; ActionSystem has not decremented
        // it yet (order 250 < 300), so the recorded expected end is the action's real duration.
        var durationTicks = action.TimeRemaining > 0f
            ? (int)Math.Round(action.TimeRemaining * ticksPerSecond)
            : 0;

        ledgers.For(networkId).Observe(VocabularyOf(action.Type), currentTick, durationTicks, currentDayStart);
    }

    private static string VocabularyOf(ActionType action)
    {
        var index = (int)action;
        return (uint)index < (uint)ActionVocabulary.Length ? ActionVocabulary[index] : GenosActionLedger.IdleAction;
    }

    private static long PositiveModulo(long value, int modulus)
    {
        var result = value % modulus;
        return result < 0 ? result + modulus : result;
    }
}
