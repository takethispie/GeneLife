namespace Genelife.Api.DTOs;

/// <summary>
/// The one place a new world's population is decided (t_2f5f2dff). Both creation
/// paths resolve through <see cref="Resolve"/> — <c>POST /api/map/create</c> supplies
/// the admin's explicit count, <c>POST /api/simulation/start</c> supplies none and
/// gets the world's default — so the two cannot drift into separate rules.
/// </summary>
public static class WorldPopulation
{
    /// <summary>
    /// The most genoses a world may be created with
    /// (<c>POST /api/map/create { population }</c> is rejected above this).
    /// </summary>
    public const int Maximum = 5000;

    /// <summary>
    /// The population a world is created with when creation names no count — the ruled
    /// default world population, lowered from 5,000 to 2,500 on the PO's instruction
    /// (2026-11-30). The placement rule the population lands under is
    /// docs/research/initial-population-distribution.md. It sits below
    /// <see cref="Maximum"/>: an explicit <c>POST /api/map/create { population }</c> may
    /// still ask for a larger world than the default, up to that ceiling.
    /// </summary>
    public const int Default = 2500;

    /// <summary>The population seed a world is created with when creation names none.</summary>
    public const int DefaultSeed = 1;

    /// <summary>
    /// Resolves the population a world is created with: an explicit count is honoured
    /// as given (clamped to <see cref="Maximum"/> — an explicit zero is an admin asking
    /// for an empty world), and an absent count (start has no body) is the world's
    /// <see cref="Default"/>.
    /// </summary>
    public static int Resolve(int? requested) =>
        requested is null ? Default : Math.Clamp(requested.Value, 0, Maximum);
}

/// <summary>
/// Destructive admin world reset. When a map already exists the caller must set
/// <see cref="Confirm"/> so the API does not replace the world by accident.
/// </summary>
public sealed record CreateMapRequest(
    int Seed,
    int Width,
    int Height,
    int Population,
    int PopulationSeed,
    int? Adults,
    int? Children,
    bool Confirm);

public sealed record CreateMapResult(
    string MapId,
    int Version,
    int LayoutVersion,
    int Seed,
    int Width,
    int Height,
    int Buildings,
    int Population,
    int Players,
    long ElapsedMs,
    long StartTick);

/// <summary>
/// Broadcast after an admin reset so live clients can drop stale map/world state
/// and request a fresh Welcome, map snapshot and world snapshot.
/// </summary>
public sealed class WorldResetMessage
{
    public string MapId { get; set; } = string.Empty;
    public int MapVersion { get; set; }
    public int LayoutVersion { get; set; }
    public int Seed { get; set; }
    public long Tick { get; set; }
}
