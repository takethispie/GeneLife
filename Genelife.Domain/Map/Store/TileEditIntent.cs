namespace Genelife.Map.Store;

/// <summary>
/// What a journal delta <b>meant</b>, stored beside the value it produced.
///
/// <para>
/// PO ruling 2026-12-03 (§2 of the world-gen plan's open decisions): <b>no undo</b> is built, but the
/// door stays open, so the journal record carries the intent <i>from the first record</i>. Retrofitting
/// attribution into a delta-only journal is the expensive direction; one discriminator and a couple of
/// parameters now cost nothing and change no behaviour.
/// </para>
///
/// <para>
/// The authoritative record is always the <see cref="ChunkStore"/>'s materialised delta — replaying an
/// intent is never authoritative, because one generator change would silently produce different ground
/// (<c>docs/research/grid-map-mutation.md</c> §5).
/// </para>
///
/// <para>
/// <b>Value domain (PO ruling §4):</b> terraforming covers <b>ground covers only</b> (pave / soil).
/// Water level and elevation stay world-owned, so <see cref="TileEditKind.Pave"/> and
/// <see cref="TileEditKind.Soil"/> are the only kinds this phase's future command layer (P3) may write;
/// validation lives there, not here — this card only makes the intent exist.
/// </para>
/// </summary>
public enum TileEditKind : byte
{
    /// <summary>No intent recorded (a raw write). Never produced by the command layer.</summary>
    None = 0,

    /// <summary>Pave the ground: a walking or road surface laid over a tile.</summary>
    Pave = 1,

    /// <summary>Terraform the ground cover to soil (the non-water ground cover).</summary>
    Soil = 2,

    /// <summary>A building's footprint claimed the tile (P3, <c>PlaceBuilding</c>).</summary>
    PlaceBuilding = 3,

    /// <summary>A lot's zone changed (P3, <c>Zone</c>).</summary>
    Zone = 4
}

/// <summary>
/// A journal record's intent: <see cref="Kind"/> plus its few parameters.
///
/// <para>
/// The parameters are deliberately opaque shorts: they are whatever the producing command wants to be
/// able to reconstruct later (a palette fill, a variant, a footprint id low word). Nothing in P1 reads
/// them, and <b>nothing may rely on their meaning before P3 defines it</b> — they exist so the journal
/// schema does not have to widen when undo/audit/tooling arrives.
/// </para>
/// </summary>
public readonly record struct TileEditIntent(TileEditKind Kind, short Parameter0 = 0, short Parameter1 = 0)
{
    /// <summary>The absence of an intent — a raw store write.</summary>
    public static readonly TileEditIntent None = new(TileEditKind.None);
}
