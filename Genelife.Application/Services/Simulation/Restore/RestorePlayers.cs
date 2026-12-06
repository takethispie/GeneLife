using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Arch.Core;
using Arch.Core.Extensions;
using Genelife.Api.Appearance;
using Genelife.Api.Consumption;
using Genelife.Application.Causes;
using Genelife.Api.DTOs;
using Genelife.Api.Social;
using Genelife.Appearance;
using Genelife.Api.Persistence;
using Genelife.Api.Snapshots;
using Genelife.Api.Commands;
using Genelife.Api.Repositories;
using Genelife.Components.Company;
using Genelife.Components.Consumption;
using Genelife.Consumption;
using Genelife.Components.Employment;
using Genelife.Components.Family;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Life;
using Genelife.Components.Map;
using Genelife.Components.Player;
using Genelife.Components.Social;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Family;
using Genelife.Housing;
using Genelife.Life;
using Genelife.Map;
using Genelife.Map.Store;
using Genelife.Map.Store.Commands;
using Genelife.Messages.Events;
using Genelife.Player;
using Genelife.Social;
using Genelife.Application.Systems;
using Genelife.Values;
using Microsoft.Extensions.Logging;

namespace Genelife.Api.Services;

/// <summary>The player registry: one profile per saved player, bound to its restored genos.</summary>
internal sealed class RestorePlayers : RestoreStep
{
    public RestorePlayers(SimulationEngine engine, RestoredWorld restored) : base(engine, restored)
    {
    }

    /// <summary>Applies this step; the caller holds the world write lock.</summary>
    public void Apply()
    {
        var state = Restored.State;
        var entities = Restored.Entities;
        var genosEntities = Restored.Genoses;

        playerRegistry.Clear();
        foreach (var persisted in entities.PlayerProfiles)
        {
            Entity genos = Entity.Null;
            if (persisted.GenosNetworkId != 0 &&
                genosEntities.TryGetValue(persisted.GenosNetworkId, out var resolvedGenos))
                genos = resolvedGenos;

            var profile = playerRegistry.GetOrCreate(persisted.PlayerId, genos, persisted.CreatedTick);
            profile.ContinuationPolicy = Enum.TryParse<PlayerContinuationPolicy>(
                persisted.ContinuationPolicy, ignoreCase: true, out var policy)
                ? policy
                : PlayerContinuationPolicy.Respawn;
            profile.AwaitingContinuation = persisted.AwaitingContinuation || genos == Entity.Null;
            profile.Observer = persisted.Observer;
            profile.CreatedTick = persisted.CreatedTick;
            profile.LastActionTick = persisted.LastActionTick;
            profile.LastSequence = persisted.LastSequence;
            profile.LastGenosNetworkId = persisted.GenosNetworkId;
            profile.LastGenosName = persisted.LastGenosName;
            profile.LastGenosAge = persisted.LastGenosAge;
            profile.LastGenosTraits = persisted.LastGenosTraits;
            profile.LastGenosHouseholdNetworkId = persisted.LastGenosHouseholdNetworkId;
            profile.LastGenosDeathTick = persisted.LastGenosDeathTick;
            profile.PendingRespawnGenosNetworkId = persisted.PendingRespawnGenosNetworkId;

            if (genos != Entity.Null && world!.IsAlive(genos) && !world.Has<Dead>(genos) &&
                !persisted.AwaitingContinuation && !world.Has<PlayerControlled>(genos))
            {
                world.Add(genos, new PlayerControlled(persisted.PlayerId));
            }
        }

        socialGraph.Restore(new Genelife.Social.SocialGraphSnapshot(
            entities.SocialEdges.Select(edge => new Genelife.Social.SocialEdge
            {
                FromPlayerId = edge.FromPlayerId,
                ToPlayerId = edge.ToPlayerId,
                Kind = edge.Kind,
                SinceTick = edge.SinceTick,
                Source = edge.Source
            }).ToArray(),
            entities.SocialRequests.Select(request => new Genelife.Social.SocialRequest
            {
                Id = request.Id,
                FromPlayerId = request.FromPlayerId,
                ToPlayerId = request.ToPlayerId,
                Kind = request.Kind,
                Status = request.Status,
                CreatedTick = request.CreatedTick,
                ExpiresTick = request.ExpiresTick
            }).ToArray(),
            socialGraph.Reports())
        {
            Restrictions = entities.SocialRestrictions.Select(restriction =>
                new Genelife.Social.SocialRestriction(
                    restriction.ActionId,
                    restriction.PlayerId,
                    restriction.UntilTick,
                    restriction.ChatBlocked,
                    restriction.ActivityBlocked,
                    restriction.InvitationsBlocked,
                    restriction.Reason,
                    restriction.CreatedTick)).ToArray()
        });

        socialPrivacy?.Restore(entities.SocialSettings.Select(setting =>
            new Genelife.Social.SocialPrivacySetting(
                setting.PlayerId,
                setting.ShowDisplayName,
                setting.AllowNearbyForNonFriends,
                setting.FriendsOnlyMessages)));

        playerRelationships?.RestoreInvitations(state.PlayerRelationshipInvitations
            .Select(invitation => new Genelife.Family.PlayerRelationshipInvitation
            {
                Id = invitation.Id,
                FromPlayerId = invitation.FromPlayerId,
                ToPlayerId = invitation.ToPlayerId,
                Kind = Enum.TryParse<Genelife.Components.Family.FamilyInvitationKind>(
                    invitation.Kind, out var kind) ? kind : Genelife.Components.Family.FamilyInvitationKind.Partnership,
                Status = Enum.TryParse<Genelife.Components.Family.FamilyInvitationStatus>(
                    invitation.Status, out var status) ? status : Genelife.Components.Family.FamilyInvitationStatus.Cancelled,
                CreatedTick = invitation.CreatedTick,
                ExpiresTick = invitation.ExpiresTick
            }));
    }
}
