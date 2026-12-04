namespace Genelife.Map;

public sealed record MovementOptions
{
    public static readonly MovementOptions Default = new();
    public float PlayerSpeedTilesPerSecond { get; init; } = 4f;
    public int PathRequestBudgetPerTick { get; init; } = 32;
    /// <summary>
    /// Hard cap on pathfinder expansions per tick across all requests. A single
    /// pathological path can no longer consume the whole tick budget.
    /// </summary>
    public int MaxPathIterationsPerTick { get; init; } = 16_384;
    /// <summary>
    /// A <b>performance guard</b>, not a design number (GLF-77/79, measured 2026-12-05): it bounds a
    /// route's length AND the nodes expanded, because a search bounded only by length sprayed ~20 GB in
    /// one tick at the 32,000 extent. Cost ≈3.3 µs/expansion, so a failed request costs ≈12 ms at this
    /// cap — a quarter of the tick's pathfinding budget. The design number is how far a session can walk
    /// (<c>PlayerOnboarding.WalkBudgetTiles</c> = 512); when a walk is refused here, the answer is the
    /// geometry, not this constant.
    /// </summary>
    public int MaxPathLength { get; init; } = 4096;
}
