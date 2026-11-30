namespace Genelife.Map.Generation.Raster;

/// <summary>
/// Tuning for the rasteriser and dressing pass. The riverbank numbers are the
/// PO ruling in <c>docs/research/world-generation/README.md</c> §10.2: smooth
/// over 2–3 tiles in two stages, never narrower than 3 tiles, and exempt small
/// ponds/ox-bows.
/// </summary>
public sealed record RasteriserOptions
{
    public static readonly RasteriserOptions Default = new();

    /// <summary>Chaikin corner-cutting iterations on the bank curve — the study allows 1–2.</summary>
    public int ChaikinIterations { get; init; } = 2;

    /// <summary>Minimum river width in tiles after smoothing (§10.2, invariant 2).</summary>
    public int MinRiverWidth { get; init; } = 3;

    /// <summary>Tile area below which a lake component is exempt from smoothing (§10.2, invariant 4).</summary>
    public int SmallFeatureAreaTiles { get; init; } = 25;

    /// <summary>The cleanup window in tiles — the study's "2–3 tile" raster pass.</summary>
    public int CleanupWindowTiles { get; init; } = 2;

    /// <summary>Width of the shore/verge dressing band in tiles.</summary>
    public int ShoreBandTiles { get; init; } = 2;
}
