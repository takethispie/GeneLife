namespace Genelife.Map.Generation.Roads;

/// <summary>
/// The five road width classes of
/// <c>docs/research/world-generation/03-roads-rectilinear/README.md</c> §0 (the study's own C#
/// shape). The numeric values are part of the road layer (a byte per tile), so the order is fixed
/// and new classes are appended.
///
/// <para>
/// A <see cref="RoadClass"/> is the <b>authority</b> for a road's width; the tile mask is a derived
/// cache (§3, Option C). <see cref="RoadWidths"/> maps a class to its even tile width.
/// </para>
/// </summary>
public enum RoadClass : byte
{
    /// <summary>Countryside lane / footway — the 2-tile <b>floor</b>, not a fixed width (§1).</summary>
    Lane = 0,

    /// <summary>Local residential street, 6 tiles.</summary>
    Local = 1,

    /// <summary>Collector street, 12 tiles.</summary>
    Collector = 2,

    /// <summary>Arterial / avenue, 20 tiles.</summary>
    Arterial = 3,

    /// <summary>Boulevard / parkway, 32 tiles — two carriageways plus an excepted median (§5).</summary>
    Boulevard = 4,

    /// <summary>
    /// Inter-settlement highway, 40 tiles — the <b>thickest, most continuous</b> class: very few,
    /// very long, tying the settlements together. Appended after <see cref="Boulevard"/> so every
    /// existing class keeps its byte value.
    /// </summary>
    Highway = 5
}

/// <summary>
/// The width table of §1 / §2.3: <b>all widths are even</b>. Even widths are not cosmetic — with
/// <c>w1</c> and <c>w2</c> the centring offset <c>(w1 − w2)/2</c> is integral only when the two
/// widths share parity, so an odd class would force a half-tile shift and a visible 1-tile jog at
/// every junction (§2.3). <see cref="Of"/> is the single place a width is read; the validator's
/// width-monotonicity test exists to catch an off-by-one here (§9, test 4).
/// </summary>
public static class RoadWidths
{
    /// <summary>Tiles; indexed by <see cref="RoadClass"/>. All even — see §2.3.</summary>
    public static readonly int[] Tiles = [2, 6, 12, 20, 32, 40];

    /// <summary>The width in tiles of one class.</summary>
    public static int Of(RoadClass roadClass) => Tiles[(int)roadClass];

    /// <summary>Lane is the floor class; nothing may be narrower (§1).</summary>
    public const RoadClass FloorClass = RoadClass.Lane;

    /// <summary>True when every class's width is even — the §2.3 rule, as a runtime check.</summary>
    public static bool AllEven()
    {
        foreach (var width in Tiles)
        {
            if (width % 2 != 0)
                return false;
        }

        return true;
    }

    /// <summary>The narrowest legal width: the countryside-lane floor of 2 tiles (§1).</summary>
    public static int MinimumTiles => Tiles[(int)FloorClass];

    /// <summary>A stable one-letter label for the ASCII road map the measurement harness prints.</summary>
    public static char Glyph(RoadClass roadClass) => roadClass switch
    {
        RoadClass.Lane => '-',
        RoadClass.Local => 'l',
        RoadClass.Collector => 'c',
        RoadClass.Arterial => 'A',
        RoadClass.Boulevard => 'B',
        RoadClass.Highway => 'H',
        _ => '?'
    };
}
