namespace Genelife.Map.Generation.Zoning;

/// <summary>
/// Tuning for land use (world-generation pass 7 of
/// <c>docs/research/world-generation/00-architecture.md</c> §3, specified by
/// <c>02-settlements-and-zoning/README.md</c> §2, §7, §8).
/// </summary>
public sealed record ZoneOptions
{
    public static readonly ZoneOptions Default = new();

    /// <summary>
    /// The zoning lattice, in tiles (§8.1). Real blocks are 80–120 m and §8.1 prescribes a
    /// <b>provisional 96-tile lattice</b> until stream 03 emits the real road blocks — but a shipped
    /// 96-tile block is <b>larger than the 64-tile chunk</b> the map is streamed in, so the whole-canvas
    /// view was a mosaic of uniform squares and every argmax boundary snapped to a block edge. The
    /// study's own figure for this step is an <b>argmax at a 24-tile sub-lattice</b> (§8, step E); 32
    /// is the largest value that still puts two blocks in every 64-tile chunk, so a fill can change
    /// inside a chunk, at half the block count (and so half the generation cost) of 24.
    /// </summary>
    public int BlockTiles { get; init; } = 32;

    /// <summary>
    /// §4's "is this urban at all" boundary: the urban class set is swapped in above this
    /// intensity and the rural mosaic below it. It is <b>jittered per tile</b> so the swap is a
    /// ragged edge and not a contour.
    /// </summary>
    public int UrbanMaskThresholdPerMille { get; init; } = 220;

    /// <summary>Per-tile jitter added to the urban mask, in per mille of intensity (§2's noise, on the mask).</summary>
    public int UrbanMaskJitterPerMille { get; init; } = 40;

    /// <summary>Kernel exponent for hamlets and villages — a near-exponential foot (σ = 1.0–1.3, §4).</summary>
    public int VillageSigmaPerMille { get; init; } = 1100;

    /// <summary>Kernel exponent for towns and cities — a flat core with a decisive edge (σ = 1.4–1.7, §4).</summary>
    public int CitySigmaPerMille { get; init; } = 1550;

    /// <summary>Domain-warp amplitude as a per mille of the kernel scale (§6.2: A ≈ 0.15–0.35 × b).</summary>
    public int WarpPerMilleOfScale { get; init; } = 220;

    /// <summary>Wavelength of the domain-warp noise, in tiles.</summary>
    public int WarpWavelength { get; init; } = 900;

    /// <summary>Wavelength of the rural-mosaic fields, in tiles (§9: mosaic cells of 60–250 tiles, dominant wavelength 400–900).</summary>
    public int MosaicWavelength { get; init; } = 340;

    /// <summary>Water-distance falloff for the terrain affinity term, in tiles.</summary>
    public int WaterAffinityFalloffTiles { get; init; } = 260;

    /// <summary>§8.4 relaxation passes (iterated conditional modes) over the block lattice.</summary>
    public int RelaxationPasses { get; init; } = 3;

    /// <summary>§8.4 stochastic acceptance of a worse move, in per mille (10–20 %).</summary>
    public int RelaxationAcceptWorsePerMille { get; init; } = 150;

    /// <summary>The §8.4 relaxation's intensity weight (λ) — how strongly the field resists a compat flip.</summary>
    public int RelaxationIntensityWeightPerMille { get; init; } = 700;

    /// <summary>§8.4 min-area merge: passes over the block lattice (merges only ever grow regions, so 1–2 converge).</summary>
    public int MergePasses { get; init; } = 2;

    /// <summary>
    /// §10's default-class baseline, per mille. Nature wins any tile whose class fields do not beat it, so
    /// this is the single knob that sets §13's "empty nature fraction" (target 55–70 % at 16 km).
    /// </summary>
    public int NatureBaselinePerMille { get; init; } = 540;

    /// <summary>Per-mille jitter on the nature baseline, so the nature/rural edge is ragged (§10.3).</summary>
    public int NatureNoisePerMille { get; init; } = 140;
}
