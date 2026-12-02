namespace Genelife.Api.Services;

/// <summary>
/// The per-genos <see cref="GenosActionLedger"/> table for the served world. Process memory, one day of
/// spans per genos, no persistence: the ledger is a read model the day-ribbon endpoint reads, exactly
/// as <see cref="ScheduleEventLog"/> is for the recorded lane. Persisting per-genos action history
/// would re-inflate the event store the way <c>GenosNeedsChanged</c> did (t_e2564c46).
///
/// <para>Only touched under the simulation lock: the tick thread writes (write lock), the endpoint
/// reads (read lock), so the plain dictionary is safe.</para>
/// </summary>
public sealed class GenosActionLedgerStore
{
    private readonly Dictionary<ulong, GenosActionLedger> ledgers = new();

    /// <summary>How many genoses currently hold a ledger (diagnostic only).</summary>
    public int Count => ledgers.Count;

    /// <summary>The ledger for <paramref name="networkId"/>, created empty on first sight.</summary>
    public GenosActionLedger For(ulong networkId)
    {
        if (!ledgers.TryGetValue(networkId, out var ledger))
        {
            ledger = new GenosActionLedger();
            ledgers[networkId] = ledger;
        }

        return ledger;
    }

    /// <summary>
    /// The ledger for <paramref name="networkId"/>, or false when this world has never seen that
    /// genos (the endpoint's not-found signal — every live genos is registered on the first tick).
    /// </summary>
    public bool TryGet(ulong networkId, out GenosActionLedger ledger) =>
        ledgers.TryGetValue(networkId, out ledger!);

    /// <summary>
    /// Drops the ledgers of genoses that were not alive since the last day boundary, so a world that
    /// loses and creates people for decades does not accumulate their history for ever.
    /// </summary>
    public int RetainOnly(IReadOnlySet<ulong> liveNetworkIds)
    {
        var stale = new List<ulong>();
        foreach (var networkId in ledgers.Keys)
        {
            if (!liveNetworkIds.Contains(networkId))
                stale.Add(networkId);
        }

        foreach (var networkId in stale)
            ledgers.Remove(networkId);

        return stale.Count;
    }

    /// <summary>
    /// Settles every ledger whose genos was NOT observed on this tick — a genos who died, was
    /// despawned or otherwise left the world while an action was open. Without it that span stays open
    /// for ever, because the only thing that ever closed a span was the same genos' next action
    /// (t_be815b97). Returns how many open spans were closed.
    /// </summary>
    public int SettleUnseen(IReadOnlySet<ulong> observedThisTick, long tick, long dayStartTick)
    {
        var closed = 0;
        foreach (var (networkId, ledger) in ledgers)
        {
            if (observedThisTick.Contains(networkId))
                continue;

            if (ledger.Settle(tick, dayStartTick))
                closed++;
        }

        return closed;
    }

    /// <summary>Drops every ledger (world reset / shutdown).</summary>
    public void Clear() => ledgers.Clear();
}
