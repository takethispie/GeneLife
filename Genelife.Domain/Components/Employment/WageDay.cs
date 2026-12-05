namespace Genelife.Components.Employment;

/// <summary>
/// The in-game <b>day this employee was last paid for</b> (GLF-67).
///
/// <para><b>This is not an optimisation; it is the payment invariant.</b> Wages post at shift end and a
/// life works several short shifts (3.75 s work / 5 s cooldown) inside one in-game day, so the invariant is:
/// <b>at most one wage per employee per in-game day, and only after a shift was attended that day.</b> A day
/// is the posting period; the shift is when the money moves inside it.</para>
///
/// <para><b>One shift pays a day's wage</b> (<c>SalaryPerCycle / DaysPerMonth</c>) — the trade the PO
/// accepted so a 20-minute session contains 2–3 wages instead of 137k ledger postings. The field is
/// persisted with the employee (<c>PersistedGenos.WagePaidDay</c>): a field that decides whether someone is
/// paid twice <b>must survive a save and a load</b>.</para>
/// </summary>
public record struct WageDay
{
    /// <summary>The in-game day index (<c>tick / TicksPerDay</c>) of the last paid wage; 0 when never paid.</summary>
    public long LastPaidDay;
}
