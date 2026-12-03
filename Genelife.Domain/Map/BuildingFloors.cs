namespace Genelife.Map;

/// <summary>
/// Derives a building's storey count from facts the building already carries — its kind, its
/// placed footprint and the places it must house (units / beds / seats / pupils). This is a
/// DISPLAY fact that rides <c>MapBuildingStatus.Floors</c>; it is not a simulation axis, it is
/// not stored on the entity and no tick maintains it: the same inputs always produce the same
/// answer, on every machine.
///
/// <para>The model is the one <see cref="BuildingFootprints"/> already uses to size a footprint:
/// one occupant place needs <see cref="BuildingFootprints.TilesPerPlace"/> tiles of floor, plus the
/// kind's common area. A footprint is the MINIMUM near-square plate that holds the programme on a
/// single storey, so a freshly placed building is one storey. When the plate is too small for the
/// places it carries — the footprint was clamped at <see cref="BuildingFootprints.MaxDimension"/>,
/// or the building grew units after placement — the overflow stacks into extra storeys.</para>
///
/// <para>Return value is always &gt;= 1. A building whose placement or capacity cannot be read is
/// simply not published (the caller leaves <c>Floors</c> null) rather than claiming 0: 0 is never a
/// floor count.</para>
/// </summary>
public static class BuildingFloors
{
    /// <summary>
    /// Sanity bound for display. No lot in this world carries a 64-storey block; the clamp exists
    /// only so pathological data cannot publish an absurd number, and a real building never reaches it.
    /// </summary>
    public const int MaxFloors = 64;

    /// <summary>
    /// The storey count for one building.
    /// </summary>
    /// <param name="kind">The building's kind; it selects the common area of a floor plate.</param>
    /// <param name="footprint">The placed footprint — one storey's floor plate.</param>
    /// <param name="places">The occupant places the building must house: <c>UnitCount</c> for a
    /// residential property or shelter (beds), <c>Capacity</c> for an office or a school.</param>
    public static int For(BuildingKind kind, Footprint footprint, int places)
    {
        if (footprint.Width <= 0 || footprint.Height <= 0)
            return 1;

        var plate = (long)footprint.Width * footprint.Height;
        var usable = Math.Max(0L, plate - BuildingFootprints.CommonAreaFor(kind));
        var placesPerFloor = Math.Max(1L, usable / BuildingFootprints.TilesPerPlace);

        var needed = ((long)Math.Max(0, places) + placesPerFloor - 1) / placesPerFloor;
        return (int)Math.Clamp(needed < 1 ? 1 : needed, 1, MaxFloors);
    }
}
