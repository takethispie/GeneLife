namespace Genelife.Messages.Events;

/// <summary>
/// An employment ends (P1c): the employer and the employee, plus — added in P1c — any severance that was
/// owed but could not be paid, and the tick, so the loader can rebuild the <c>WageClaim</c> that outlives
/// the employment. Severance is stated here because the repository pays it or records it as a claim in the
/// same branch that emits this event, and nothing else carries the amount.
/// </summary>
public record EmployeeFired(
    ulong CompanyId,
    ulong GenosId,
    long UnpaidSeveranceCents = 0,
    long Tick = 0);
