namespace Genelife.Map;

/// <summary>What the interior plan read answers for one caller (GLF-34; D-V8-2's rule applied to a plan).</summary>
public enum InteriorPlanAccess
{
    /// <summary>The caller may read this building's plan.</summary>
    Allowed = 1,

    /// <summary>A dwelling the caller does not rent — <c>403 not_owner</c> → not_yours. Never 404.</summary>
    NotOwner = 2,

    /// <summary>The caller has no genos yet — <c>404 world_not_ready</c>.</summary>
    NoGenos = 3
}

/// <summary>
/// The one rule of the interior plan read: a <b>dwelling</b> is served only to the household that rents it;
/// a <b>non-dwelling</b> is public and needs no claim (GLF-34; god's ruling 2026-12-04).
///
/// <para>
/// The rule is a pure function so it is proven in CI's <c>unit</c> gate, not only through a database this
/// machine cannot start — the reason this decision is a pure function rather than a check inside the
/// endpoint. The endpoint and the engine are mappers over this decision, so neither can grow a second
/// opinion.
/// </para>
///
/// <para>
/// <b>Another dwelling is <see cref="InteriorPlanAccess.NotOwner"/>, never a 404 and never a redacted or
/// hall-only plan.</b> A 404 lets a caller probe which properties are inhabited; a redacted plan still
/// confirms the household exists; a partially-served plan is a client special case. <c>not_owner</c> is the
/// honest answer and carries no affordance.
/// </para>
///
/// <para>
/// <b><c>ownGenosNetworkId == 0</c> never means "this is mine".</b> A caller without a genos gets
/// <see cref="InteriorPlanAccess.NoGenos"/> — including for a public building — so "no id sent" can never
/// be read as "serve my own".
/// </para>
/// </summary>
public static class InteriorPlanAccessPolicy
{
    /// <summary>
    /// Decides the read. <paramref name="callerRentsThisProperty"/> is true only when the caller's household
    /// occupies a unit of <b>this</b> property; it is ignored for a non-dwelling.
    /// </summary>
    public static InteriorPlanAccess Decide(
        ulong ownGenosNetworkId,
        bool isDwelling,
        bool callerRentsThisProperty)
    {
        if (ownGenosNetworkId == 0)
            return InteriorPlanAccess.NoGenos;

        if (!isDwelling)
            return InteriorPlanAccess.Allowed;

        return callerRentsThisProperty
            ? InteriorPlanAccess.Allowed
            : InteriorPlanAccess.NotOwner;
    }
}
