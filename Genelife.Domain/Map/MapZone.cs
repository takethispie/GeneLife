namespace Genelife.Map;

/// <summary>
/// The class of a map lot — the vocabulary a building kind is placed against
/// (<see cref="WorldMap.ZoneFor"/>): a building of kind K may only stand on a K or
/// <see cref="Mixed"/> lot.
///
/// <para>
/// A lot's zone is the projection of the pipeline's argmax land use
/// (<see cref="Generation.Lots.MapZoneProjection"/>, applied by
/// <see cref="Generation.Lots.LotZoningPass"/>) plus a per-class floor — <b>where the
/// settlement graph put the lot</b>, not how far from the world centre it is. The
/// concentric centre-distance ring rule this replaced made a 16 km world one city in
/// rings; the argmax fields cross, so districts come out as wedges and pockets.
/// </para>
///
/// <list type="bullet">
/// <item><description><b>Residential</b> — the pipeline's residential densities; where
/// most housing goes.</description></item>
/// <item><description><b>Commercial</b> — the pipeline's downtown core: offices and
/// shops.</description></item>
/// <item><description><b>Education</b> — schools and campuses (the pipeline's public
/// class, split off by the floor).</description></item>
/// <item><description><b>Civic</b> — town halls, monuments and shelters.</description></item>
/// <item><description><b>Mixed</b> — the pipeline's mixed-use hamlet and the universal
/// buildable fallback: any building kind may use a Mixed lot.</description></item>
/// <item><description><b>Park</b> — the pipeline's park class.</description></item>
/// <item><description><b>Industrial</b> — the pipeline's industry, port and
/// quarry.</description></item>
/// <item><description><b>Wilderness</b> — the rural classes: the unbuilt nature the PO
/// objected to losing.</description></item>
/// </list>
/// </summary>
public enum MapZone
{
    Residential,
    Commercial,
    Education,
    Civic,
    Mixed,

    // Appended (never reordered) so existing numeric values — and anything that
    // persisted a zone — keep their meaning.
    Park,
    Industrial,
    Wilderness
}
