namespace Genelife.Components.Employment;

/// <summary>
/// The in-game <b>day</b> this employee's last attended shift was paid for (GLF-67).
///
/// <para>Wages post at shift end, and a life works several short shifts in a day; a paid shift is a day's
/// wage (<c>SalaryPerCycle / DaysPerPayCycle</c>), so the first shift that ends on a given day is the one
/// that pays and the rest of that day's shifts are free. This is the guard that keeps "per attended shift"
/// from turning into 55 payments a day — <b>a day is the posting period</b>; the shift is when the money
/// moves inside it.</para>
///
/// <para>Regenerated per run: a restored world re-pays at most the current day's wage, which is the same
/// order of magnitude as any other restore seam and needs no migration.</para>
/// </summary>
public record struct ShiftPay
{
    public long LastPaidDay;
}
