using Genelife.Messages.Events;

namespace Genelife.Economy;

/// <summary>
/// The player's payslip window (GLF-66): the last <see cref="CapacityPerGenos"/> <see cref="WagesPaid"/>
/// documents for each genos, so a player can read their OWN last N pay cycles after they are paid.
///
/// <para><b>It is a projection over the event, not a second source.</b> The only writer is the tick
/// drain in <c>SimulationEngine</c>, which hands every <see cref="WagesPaid"/> it collects to
/// <see cref="Record"/> — the same object the persistence writer appends. Nothing else constructs a
/// payslip, so the archive cannot disagree with the event.</para>
///
/// <para><b>Bounded, per genos, newest first.</b> The bound is the card's "last N pay cycles", not a
/// global cache: entries are evicted per genos, never another genos' payslip. Memory is capacity ×
/// genoses with wages, a few longs each.</para>
///
/// <para><b>What this does NOT claim:</b> the window is in-process state and does not survive a
/// restart; the durable copy of the same fact is the event store, which this route does not read.
/// A restart begins a fresh window rather than a wrong one.</para>
/// </summary>
public sealed class PayslipArchive
{
    /// <summary>The window each life keeps. Twelve daily wages is two in-game weeks of documents.</summary>
    public const int CapacityPerGenos = 12;

    private readonly object gate = new();
    private readonly Dictionary<ulong, List<WagesPaid>> byGenos = new();

    public void Record(WagesPaid payslip)
    {
        lock (gate)
        {
            if (!byGenos.TryGetValue(payslip.GenosId, out var lines))
            {
                lines = new List<WagesPaid>(CapacityPerGenos);
                byGenos[payslip.GenosId] = lines;
            }

            lines.Add(payslip);
            if (lines.Count > CapacityPerGenos)
                lines.RemoveAt(0);
        }
    }

    /// <summary>The caller's own last <paramref name="take"/> payslips, newest first.</summary>
    public IReadOnlyList<WagesPaid> Recent(ulong genosNetworkId, int take)
    {
        if (take <= 0 || genosNetworkId == 0)
            return Array.Empty<WagesPaid>();

        take = Math.Min(take, CapacityPerGenos);

        lock (gate)
        {
            if (!byGenos.TryGetValue(genosNetworkId, out var lines) || lines.Count == 0)
                return Array.Empty<WagesPaid>();

            var start = Math.Max(0, lines.Count - take);
            var recent = new List<WagesPaid>(lines.Count - start);
            for (var i = lines.Count - 1; i >= start; i--)
                recent.Add(lines[i]);
            return recent;
        }
    }

    public void Clear()
    {
        lock (gate)
            byGenos.Clear();
    }
}
