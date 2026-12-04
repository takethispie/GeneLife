using Arch.Core;
using Genelife.Components.Company;
using Genelife.Components.Employment;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Life;
using Genelife.Components.Map;
using Genelife.Components.Player;
using Genelife.Components.Social;
using Genelife.Enums;
using Genelife.Map;
using Genelife.Social;

namespace Genelife.Api.Services;

/// <summary>
/// The ONE place entering a building commits: the venue branch, the role branch, the
/// <see cref="CurrentAction"/> write and the walk's cancellation.
///
/// <para>
/// <c>UseBuildingIntent</c> (the hub's own use-building command) and the action path's
/// <c>EnterBuilding</c> (<see cref="PlayerActionService"/>) both call this. GLF-28 exists for the same
/// reason GLF-26 did: the dial had two commit paths, one of which refused, and a client-side routing
/// special case is the thing that rots. This is the join — the range rule, the sequence rule and the
/// malformed body stay with the caller that owns them.
/// </para>
///
/// <para>
/// The rule itself is unchanged from <c>SimulationEngine.ApplyUseBuildingIntent</c>, which is where it
/// lived: a venue goes through <see cref="VenueService.TryEnter"/> and its own refusal codes; a home is
/// <see cref="ActionType.Sleeping"/>; a school is <see cref="ActionType.Studying"/>; a genos' own office
/// is <see cref="ActionType.Working"/> and records work presence. Anything else is
/// <c>role_not_allowed</c>. A refusal is reported by code so the dial renders it, never by a bare false.
/// </para>
/// </summary>
public static class UseBuildingCommand
{
    /// <summary>
    /// Enters <paramref name="building"/> on behalf of <paramref name="genos"/>. Returns false with a
    /// canonical refusal code when the building cannot be used; the caller has already resolved the
    /// building, its placement, ownership and range.
    /// </summary>
    /// <param name="recordWork">Called for the Working role — the same <c>RecordWorkPresence</c> the hub path uses.</param>
    public static bool TryEnter(
        World world,
        string playerId,
        Entity genos,
        Entity building,
        VenueService? venues,
        MovementIndex? movementIndex,
        Action<Entity, long>? recordWork,
        long tick,
        out string? code,
        out string? message)
    {
        code = null;
        message = null;

        if (world.Has<SocialVenue>(building))
        {
            if (venues is null)
            {
                code = "venue_unavailable";
                message = "The venue is not available";
                return false;
            }

            if (!venues.TryEnter(playerId, building, tick, out var venueCode, out var venueMessage))
            {
                code = venueCode.Length == 0 ? "venue_unavailable" : venueCode;
                message = venueMessage.Length == 0 ? "The venue is not available" : venueMessage;
                return false;
            }

            CancelWalk(world, genos, movementIndex);
            return true;
        }

        ActionType? action = null;
        if (world.Has<Property>(building))
        {
            action = ActionType.Sleeping;
        }
        else if (world.Has<Office>(building))
        {
            if (!world.Has<Employee>(genos) || world.Get<Employee>(genos).Office != building)
            {
                code = "role_not_allowed";
                message = "You cannot use this building";
                return false;
            }

            action = ActionType.Working;
        }
        else if (world.Has<School>(building))
        {
            action = ActionType.Studying;
        }

        if (action is null)
        {
            code = "role_not_allowed";
            message = "You cannot use this building";
            return false;
        }

        var current = new CurrentAction(action.Value, action.Value == ActionType.Studying ? 60f : 0f);
        if (world.Has<CurrentAction>(genos))
            world.Get<CurrentAction>(genos) = current;
        else
            world.Add(genos, current);

        if (action.Value == ActionType.Working)
            recordWork?.Invoke(genos, tick);

        CancelWalk(world, genos, movementIndex);
        return true;
    }

    private static void CancelWalk(World world, Entity genos, MovementIndex? movementIndex)
    {
        if (world.Has<MoveTarget>(genos))
        {
            var target = world.Get<MoveTarget>(genos);
            target.HasTarget = false;
            world.Get<MoveTarget>(genos) = target;
        }

        movementIndex?.Clear(genos);
    }
}
