namespace Genelife.Map.Store.Commands;

/// <summary>
/// The one kind of mutation the command layer accepts today
/// (<c>docs/plans/worldgen-rewrite/README.md</c> §4 P3).
///
/// <para>
/// There is deliberately no command bus, no plugin registry and no queue: a command is a value the
/// <see cref="TerrainEditService"/> validates and applies, and the <c>Kind</c> exists so the intent
/// discriminator on the wire and in the journal has one source. Adding a second kind is a factory
/// method here plus a case in the service — not a new framework.
/// </para>
/// </summary>
public enum TerrainEditCommandKind : byte
{
    /// <summary>Paint a ground cover over a rectangle of tiles.</summary>
    PaintGround = 1
}

/// <summary>
/// A request to change the world's <b>ground</b> — the value object the mutation command layer accepts
/// (<c>docs/plans/worldgen-rewrite/README.md</c> §4 P3, design
/// <c>docs/research/grid-map-mutation.md</c> §5 "every mutation is a command").
///
/// <para>
/// <b>A command is not a write.</b> <see cref="ChunkStore.Write"/> is the primitive that rejects only
/// what it cannot address; this object carries the <i>intent</i>, and <see cref="TerrainEditService"/>
/// decides whether the intent is legitimate <b>before</b> a single delta is appended, so a refused
/// command leaves the journal, the chunk revisions and <see cref="ChunkStore.EditRevision"/> untouched.
/// </para>
///
/// <para>
/// <b>Ground covers only (PO ruling 2026-12-03).</b> <see cref="Value"/> is a <see cref="TileFlags"/>
/// ground cover — <see cref="TileFlags.Land"/>, <see cref="TileFlags.Road"/>, or both — and the service
/// refuses anything else by name. Water level and elevation are <b>world-owned</b>: they are not
/// <see cref="TileFlags"/> values at all (elevation lives in the generation fields, and
/// <see cref="TileFlags.Water"/> is the water family), so no command can express them; a value that
/// carries the water bit is refused explicitly rather than silently ignored.
/// </para>
///
/// <para>
/// <b>Intent, not replay.</b> <see cref="Intent"/> is recorded beside every delta the command appends
/// (<see cref="TileEditIntent"/>), which keeps the undo/audit door open without building undo. Replaying
/// an intent is never authoritative — the materialised delta is (<c>grid-map-mutation.md</c> §5).
/// </para>
/// </summary>
public sealed class TerrainEditCommand
{
    private TerrainEditCommand(TerrainEditCommandKind kind, MapBounds rect, TileFlags value, TileEditIntent intent)
    {
        Kind = kind;
        Rect = rect;
        Value = value;
        Intent = intent;
    }

    /// <summary>The command kind. <see cref="TerrainEditCommandKind.PaintGround"/> is the only one.</summary>
    public TerrainEditCommandKind Kind { get; }

    /// <summary>The inclusive tile rectangle to paint, in world tile coordinates.</summary>
    public MapBounds Rect { get; }

    /// <summary>The ground cover to paint. Validated by <see cref="TerrainEditService"/> before any write.</summary>
    public TileFlags Value { get; }

    /// <summary>
    /// What the edit meant, recorded on every delta the command appends. <see cref="TileEditKind.Pave"/>
    /// for a road surface, <see cref="TileEditKind.Soil"/> for bare land, and
    /// <see cref="TileEditIntent.None"/> for a value the service will refuse (so a refused command can
    /// never leave an intent in the journal).
    /// </summary>
    public TileEditIntent Intent { get; }

    /// <summary>
    /// The single command the layer accepts: paint <paramref name="value"/> over <paramref name="rect"/>.
    /// </summary>
    public static TerrainEditCommand PaintGround(MapBounds rect, TileFlags value) =>
        new(TerrainEditCommandKind.PaintGround, rect, value, IntentFor(value));

    /// <summary>The intent a ground cover carries: pave for a road surface, soil for bare land.</summary>
    private static TileEditIntent IntentFor(TileFlags value)
    {
        if (!TerrainGroundCover.IsGroundCover(value))
            return TileEditIntent.None;

        var kind = (value & TileFlags.Road) != 0 ? TileEditKind.Pave : TileEditKind.Soil;

        // Parameter0 carries the painted value itself: the parameters are opaque to P1 and exist so
        // the journal schema does not have to widen when undo/audit/tooling arrives.
        return new TileEditIntent(kind, (short)(byte)value);
    }

    public override string ToString() => $"{Kind} {Value} over {Rect}";
}

/// <summary>
/// The ground-cover value domain, in one place so the command, the service and the API cannot drift.
///
/// <para>
/// A ground cover is a <see cref="TileFlags"/> value that carries <b>no</b> water/overlay bit and <b>at
/// least one</b> of <see cref="TileFlags.Land"/> / <see cref="TileFlags.Road"/>. Exactly three values
/// qualify: <c>Land</c>, <c>Road</c> and <c>Land|Road</c>. Everything else is refused by name —
/// <c>Water</c> (world-owned water level), <c>Occupied</c>/<c>Reserved</c> (the map's sparse overlays,
/// not ground) and <c>None</c>.
/// </para>
/// </summary>
public static class TerrainGroundCover
{
    /// <summary>Bits that make a value something other than a ground cover.</summary>
    public const TileFlags NonGroundBits = TileFlags.Water | TileFlags.Occupied | TileFlags.Reserved;

    /// <summary>The ground-cover bits: <c>Land</c> and <c>Road</c>, and nothing else.</summary>
    public const TileFlags GroundBits = TileFlags.Land | TileFlags.Road;

    /// <summary>
    /// True when <paramref name="value"/> is a ground cover the command layer may paint:
    /// <b>exactly</b> one of the three values <c>Land</c>, <c>Road</c>, <c>Land|Road</c>. Any other bit —
    /// water, an overlay, or an unknown high bit — makes it something else.
    /// </summary>
    public static bool IsGroundCover(TileFlags value) =>
        value != TileFlags.None && ((byte)value & ~(byte)GroundBits) == 0;

    /// <summary>
    /// Why <paramref name="value"/> is not a ground cover, named by family — <c>Water</c> first, because
    /// that is the ruling the refusal exists for. Only meaningful when
    /// <see cref="IsGroundCover"/> is false.
    /// </summary>
    public static string RejectionFamily(TileFlags value)
    {
        if ((value & TileFlags.Water) != 0)
            return "Water";
        if ((value & TileFlags.Occupied) != 0)
            return "Occupied";
        if ((value & TileFlags.Reserved) != 0)
            return "Reserved";
        if (value == TileFlags.None)
            return "None";
        return value.ToString();
    }

    /// <summary>The refusal message for a non-ground value: the family, and why it is world-owned.</summary>
    public static string RejectionMessage(TileFlags value)
    {
        var family = RejectionFamily(value);
        return family switch
        {
            "Water" => "Water is not a ground cover: the water level is world-owned and no command may write it.",
            "Occupied" => "Occupied is not a ground cover: a building footprint owns the tile and paving under a building is out of scope.",
            "Reserved" => "Reserved is not a ground cover: the tile is reserved by a lot.",
            "None" => "None is not a ground cover: an empty tile has no ground to paint.",
            _ => $"'{family}' is not a ground cover: terraforming writes land and road only."
        };
    }
}
