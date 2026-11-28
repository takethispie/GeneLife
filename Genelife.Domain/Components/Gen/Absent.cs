namespace Genelife.Components.Gen;

/// <summary>
/// Per-entity marker: the genos's owning player is NOT connected, so the genos is
/// simulated as an absent player's genos. It is the input to the one presence
/// predicate in the tick loop: AI systems (Decision/Hiring/JobSeeker) act only for
/// genoses WITHOUT this marker while online, and needs decay plus the needs death
/// gate run only for genoses that do not carry it (WithNone&lt;Absent&gt;).
///
/// Deliberately per-entity and not a query over the engine's disconnected-player
/// registry, because a query filter cannot read that registry: the marker is the
/// bridge from the engine's presence bookkeeping into the ECS queries.
///
/// Set/cleared by <c>PlayerPresenceSystem</c>, which derives it from the engine's
/// <c>disconnectedPlayers</c> registry at the top of every tick, and established
/// for every player-owned genos at world load (nobody is connected during a load,
/// so absent is the correct initial state).
/// </summary>
public record struct Absent
{
    /// <summary>Tick at which the marker was set.</summary>
    public long SinceTick;

    public Absent(long sinceTick)
    {
        SinceTick = sinceTick;
    }
}
