using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Genelife.Api.Commands;
using Genelife.Api.DTOs;
using Genelife.Enums;
using Genelife.Map;

namespace Genelife.Api.Services;

/// <summary>
/// Builds one building's interior plan from persisted facts (ch.08 §8.5(3); track-05 interiors spec §1, §6).
///
/// <para>
/// The plan is <b>derived, not stored</b>: rooms and objects come from <see cref="Kind"/> and the footprint
/// area, bedrooms from the <b>unit's</b> capacity, occupancy from the household — no new table, no new
/// component, no schema bump.
/// </para>
///
/// <para>
/// <b>Closed vocabularies.</b> <see cref="RoomTypes"/> is exactly the spec's nine and
/// <see cref="RoomObjects"/> binds only the object types the spec allows in each room; a room type or
/// object type that is not in these tables is not in the plan. A new one is a spec conversation, not a
/// builder change.
/// </para>
///
/// <para>
/// <b>Empty affordances are a fact.</b> Today only a venue's table and bench carry an evaluable wire action
/// (<c>PerformVenueActivity</c>); every other object is geometry with an empty list, and the client draws it
/// and says nothing. Nothing here invents an affordance to fill a list.
/// </para>
/// </summary>
public static class InteriorPlanBuilder
{
    /// <summary>The spec's nine room types, closed.</summary>
    public static readonly IReadOnlyList<string> RoomTypes = new[]
    {
        "hall", "living", "kitchen", "bedroom", "bath",
        "office", "classroom", "shopfloor", "storeroom"
    };

    // The objects the spec allows in each room (§1's "Objects allowed" column), in drawing order.
    private static readonly Dictionary<string, string[]> RoomObjects = new(StringComparer.Ordinal)
    {
        ["hall"] = Array.Empty<string>(),
        ["living"] = new[] { "sofa", "table", "hearth" },
        ["kitchen"] = new[] { "table", "larder" },
        ["bedroom"] = new[] { "bed", "wardrobe" },
        ["bath"] = new[] { "bath", "toilet" },
        ["office"] = new[] { "desk" },
        ["classroom"] = new[] { "blackboard", "desk" },
        ["shopfloor"] = new[] { "shelf", "counter" },
        ["storeroom"] = new[] { "shelf" }
    };

    // (base programme, repeated room, cap) per building kind, §1.1.
    private static (string[] Base, string Repeated, int Cap) Programme(BuildingKind kind) => kind switch
    {
        BuildingKind.Residential => (new[] { "hall", "living", "kitchen", "bath", "bedroom" }, "bedroom", 2),
        BuildingKind.Office => (new[] { "hall", "storeroom", "office" }, "office", 4),
        BuildingKind.School => (new[] { "hall", "storeroom", "classroom" }, "classroom", 4),
        BuildingKind.Store => (new[] { "hall", "storeroom", "shopfloor" }, "shopfloor", 3),
        BuildingKind.Civic => (new[] { "hall", "storeroom", "office" }, "office", 3),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown building kind.")
    };

    /// <summary>
    /// The room programme for a building: the base list, the repeated room <c>extra</c> times beyond the
    /// base, and — for a dwelling — bedrooms from the unit's capacity, never from the footprint.
    /// </summary>
    public static IReadOnlyList<string> Program(BuildingKind kind, int width, int height, int? unitCapacity)
    {
        var (baseProgramme, repeated, cap) = Programme(kind);
        var area = width * height;
        var extra = Math.Clamp((area - 20) / 40, 0, cap - 1);

        var rooms = new List<string>(baseProgramme);
        for (var i = 0; i < extra; i++)
            rooms.Add(repeated);

        if (kind != BuildingKind.Residential)
            return rooms;

        // Bedrooms follow the UNIT, not the footprint (§1.1): one at capacity ≤ 2, two at ≥ 3. `extra`
        // never applies to bedrooms, so remove the repeats and set the count from the unit.
        rooms.RemoveAll(room => string.Equals(room, "bedroom", StringComparison.Ordinal));
        var bedrooms = (unitCapacity ?? 1) <= 2 ? 1 : 2;
        var insertAt = rooms.FindIndex(room => string.Equals(room, "bath", StringComparison.Ordinal));
        if (insertAt < 0) insertAt = rooms.Count;
        for (var i = 0; i < bedrooms; i++)
            rooms.Insert(insertAt + 1 + i, "bedroom");

        return rooms;
    }

    /// <summary>
    /// Builds the plan. <paramref name="source"/> carries the persisted facts only; nothing here reads a
    /// clock, a ledger or a pantry.
    /// </summary>
    public static InteriorPlanDto Build(InteriorPlanSource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var programme = Program(source.Kind, source.Width, source.Height, source.UnitCapacity);
        var rooms = new List<InteriorRoomDto>(programme.Count);

        for (var index = 0; index < programme.Count; index++)
        {
            var roomType = programme[index];
            var roomId = string.Create(CultureInfo.InvariantCulture, $"room:{roomType}:{index}");
            var objects = new List<InteriorObjectDto>();

            foreach (var objectType in RoomObjects[roomType])
            {
                var objectId = string.Create(CultureInfo.InvariantCulture, $"object:{roomId}:{objectType}");
                objects.Add(new InteriorObjectDto(objectId, objectType, VenueAffordances(source, objectType)));
            }

            // A venue's furniture binds to the host building's PUBLIC room, not to a "venue" room: the
            // programme already names it (Store -> shopfloor, Civic -> hall, ruled 2026-12-04). A host whose
            // programme has neither room publishes no venue furniture — an absent object is honest where an
            // invented room is not (spec §2 rule; god's ruling overrides the old "venue" context wording).
            if (source.IsVenue && string.Equals(roomType, VenueRoomFor(source.Kind), StringComparison.Ordinal))
            {
                foreach (var furniture in VenueFurnitureFor(source.Kind))
                {
                    var furnitureId = string.Create(CultureInfo.InvariantCulture, $"object:{roomId}:{furniture}");
                    objects.Add(new InteriorObjectDto(furnitureId, furniture, VenueAffordances(source, furniture)));
                }
            }

            rooms.Add(new InteriorRoomDto(roomId, roomType, index, objects));
        }

        return new InteriorPlanDto(
            source.BuildingNetworkId,
            source.Kind == BuildingKind.Residential ? source.UnitNetworkId : null,
            source.Kind.ToString(),
            ComputeSpecHash(source),
            source.Revision,
            rooms,
            Occupancy(source),
            source.Pantry,
            source.Shop);
    }

    /// <summary>
    /// The only affordances the server can evaluate today: a venue's table and bench, which commit through
    /// the existing <c>PerformVenueActivity</c>. Everything else is geometry with an empty list — the item
    /// list (G-3), the object verbs (G-2) and the store shelf (G-5) are cards, not a builder's guess.
    /// </summary>
    /// <summary>
    /// The host room a venue's furniture sits in, among the nine the programme already produces (ruled
    /// 2026-12-04): a store's public floor is <c>shopfloor</c>, a civic building's is <c>hall</c>. Anything
    /// else has no public floor and hosts nothing.
    /// </summary>
    public static string? VenueRoomFor(BuildingKind kind) => kind switch
    {
        BuildingKind.Store => "shopfloor",
        BuildingKind.Civic => "hall",
        _ => null
    };

    /// <summary>The venue furniture each host kind publishes — the thirteen's <c>table</c>/<c>bench</c>.</summary>
    private static IReadOnlyList<string> VenueFurnitureFor(BuildingKind kind) => kind switch
    {
        BuildingKind.Store => new[] { "table" },
        BuildingKind.Civic => new[] { "bench", "table" },
        _ => Array.Empty<string>()
    };

    /// <summary>
    /// The intersection of the venue's mask and the bound object's affordances (spec §2.1, #119): a shelter
    /// whose mask has no <c>PlayGame</c> does not publish a <c>play-game</c> tag on its bench, because that
    /// tag could never be satisfied — a tag the mask forbids is an invented verb one step out. A null list
    /// means the caller supplied no mask (fixtures); production always passes
    /// <see cref="Genelife.Components.Social.SocialVenue.Activities"/>.
    /// </summary>
    private static IReadOnlyList<InteriorAffordanceDto> VenueAffordances(InteriorPlanSource source, string objectType)
    {
        if (!source.IsVenue)
            return Array.Empty<InteriorAffordanceDto>();

        var activities = new List<InteriorAffordanceDto>();

        void Add(string affordanceId, string activity)
        {
            if (source.VenueActivities is { } mask &&
                !mask.Contains(activity, StringComparer.Ordinal))
                return;

            activities.Add(new InteriorAffordanceDto(
                affordanceId,
                PlayerActionKind.PerformVenueActivity.ToString(),
                new { activity }));
        }

        if (string.Equals(objectType, "table", StringComparison.Ordinal))
        {
            Add("share-meal", "ShareMeal");
            Add("talk", "Talk");
        }
        else if (string.Equals(objectType, "bench", StringComparison.Ordinal))
        {
            Add("sit", "Sit");
            Add("talk", "Talk");
            Add("play-game", "PlayGame");
            Add("cheer", "Cheer");
        }

        return activities;
    }

    /// <summary>
    /// The three occupancy states (§3): a dwelling with a household is <c>occupied</c> head-first; a dwelling
    /// without one is <see cref="InteriorVocabulary.VacantLine"/> — never "0 residents"; a non-dwelling has
    /// <b>no occupancy field at all</b>.
    /// </summary>
    private static InteriorOccupancyDto? Occupancy(InteriorPlanSource source)
    {
        if (source.Kind != BuildingKind.Residential)
            return null;

        if (source.Occupants is null || source.Occupants.Count == 0)
            return new InteriorOccupancyDto(InteriorVocabulary.Vacant, Array.Empty<InteriorOccupantDto>());

        return new InteriorOccupancyDto(InteriorVocabulary.Occupied, source.Occupants);
    }

    /// <summary>
    /// The hash over <b>structure only</b> (§6): building id, kind, footprint, revision, unit id/tier/capacity.
    /// Rent, arrears, pantry units, tick and occupancy are deliberately absent — they move without changing
    /// the plan and would make every save after a rent payment look like a new world.
    /// </summary>
    public static string ComputeSpecHash(InteriorPlanSource source)
    {
        var canonical = string.Create(
            CultureInfo.InvariantCulture,
            $"building={source.BuildingNetworkId};kind={source.Kind};footprint={source.Width}x{source.Height};revision={source.Revision};unit={source.UnitNetworkId?.ToString(CultureInfo.InvariantCulture) ?? "none"};tier={source.UnitTier?.ToString() ?? "none"};capacity={source.UnitCapacity?.ToString(CultureInfo.InvariantCulture) ?? "none"}");

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}

/// <summary>
/// The persisted facts one plan is derived from. No clock, no ledger, no pantry, no occupancy count — those
/// are household or simulation state and are read from their own payloads (§4 rule 6).
/// </summary>
public sealed record InteriorPlanSource(
    ulong BuildingNetworkId,
    BuildingKind Kind,
    int Width,
    int Height,
    int Revision,
    ulong? UnitNetworkId = null,
    HousingTier? UnitTier = null,
    int? UnitCapacity = null,
    IReadOnlyList<InteriorOccupantDto>? Occupants = null,
    bool IsVenue = false,
    IReadOnlyList<string>? VenueActivities = null,
    InteriorPantryDto? Pantry = null,
    InteriorShopDto? Shop = null);
