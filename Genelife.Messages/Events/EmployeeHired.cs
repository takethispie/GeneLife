namespace Genelife.Messages.Events;

/// <summary>
/// An employment starts (P1c, <c>docs/plans/event-sourced-world-state.md</c> §5): the employer, the
/// position and the salary the event already carried, plus — added in P1c — the office, the seniority band
/// and the tick the hire happened at.
///
/// <para>
/// <b>Why extended rather than duplicated.</b> Hiring already has its own facts; what they did not state is
/// the office (an <c>Employee</c> without one cannot be rebuilt), the starting seniority band, and
/// <c>HiredAtTick</c>. A separate <c>employment_started</c> event beside this one would state the same
/// transition twice and could disagree with it.
/// </para>
/// </summary>
public record EmployeeHired(
    ulong CompanyId,
    ulong GenosId,
    string Position,
    long SalaryCents,
    ulong OfficeNetworkId = 0,
    string Seniority = "Associate",
    long Tick = 0);
