namespace Genelife.Map;

/// <summary>
/// The class of a map lot, decided <b>spatially</b> from the lot's centre —
/// centre-distance rings from the world centre, jittered by a coarse hash — not
/// from the lot's index in the world. See
/// <c>docs/research/road-network-zoning.md</c> §6.1: the previous quota-by-index
/// assignment had no spatial logic, so a "nature" or "industrial" region could
/// not be expressed at all.
///
/// <para>The rule per class (implemented by <see cref="MapGenerator"/>'s zone rule):</para>
/// <list type="bullet">
/// <item><description><b>Park</b> — scattered anywhere by an independent hash (the
/// large public parks the PO asked for), independent of the rings.</description></item>
/// <item><description><b>Commercial</b> — the innermost ring: offices and
/// shops.</description></item>
/// <item><description><b>Civic</b> — the next ring out: town halls and
/// monuments.</description></item>
/// <item><description><b>Education</b> — the third ring: schools and
/// campuses.</description></item>
/// <item><description><b>Mixed</b> — the middle ring and the universal buildable
/// fallback: any building kind may use a Mixed lot, so it keeps the settled area
/// buildable.</description></item>
/// <item><description><b>Residential</b> — the broad settled middle of the
/// city.</description></item>
/// <item><description><b>Industrial</b> — the outer works.</description></item>
/// <item><description><b>Wilderness</b> — the outermost ring: the unbuilt nature
/// the PO objected to losing.</description></item>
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
