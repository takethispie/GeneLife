using System.Diagnostics;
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

/// <summary>
/// The player admin commands.
/// Applies one command of its family; the caller holds the engine's write lock.
/// </summary>
internal sealed class AdminPlayerCommands : AdminCommandHandler
{
    public AdminPlayerCommands(SimulationEngine engine) : base(engine)
    {
    }

    /// <summary>Applies one command of this family.</summary>
    public object? Apply(World world, AdminCommand command)
    {
        var tick = this.tick;
        switch (command)
        {
            case SetPlayerContinuationCommand setContinuation:
            {
                if (!playerRegistry.TryGet(setContinuation.PlayerId, out var profile))
                    throw new InvalidOperationException("Player not found.");
                if (!Enum.TryParse<PlayerContinuationPolicy>(setContinuation.Policy, ignoreCase: true, out var policy))
                    throw new InvalidOperationException("Unknown continuation policy.");

                profile.ContinuationPolicy = policy;
                profile.Observer = policy == PlayerContinuationPolicy.Observer;
                economy!.Emit(new PlayerAdminActionApplied(
                    setContinuation.CommandId,
                    "set-continuation",
                    setContinuation.IssuedBy,
                    setContinuation.PlayerId,
                    setContinuation.Reason,
                    tick,
                    policy.ToString()));
                return new { playerId = profile.PlayerId, policy = policy.ToString() };
            }

            case DetachPlayerGenosCommand detach:
            {
                if (!playerRegistry.TryGet(detach.PlayerId, out var profile))
                    throw new InvalidOperationException("Player not found.");

                var previousGenosId = profile.ControlledGenos != Entity.Null &&
                                    world.IsAlive(profile.ControlledGenos)
                    ? GetNetworkId(world, profile.ControlledGenos)
                    : profile.LastGenosNetworkId;
                if (profile.ControlledGenos != Entity.Null && world.IsAlive(profile.ControlledGenos) &&
                    world.Has<PlayerControlled>(profile.ControlledGenos))
                {
                    world.Remove<PlayerControlled>(profile.ControlledGenos);
                }
                profile.LastGenosNetworkId = previousGenosId;
                profile.ControlledGenos = Entity.Null;
                profile.AwaitingContinuation = true;
                economy!.Emit(new PlayerAwaitingContinuation(
                    previousGenosId,
                    profile.PlayerId,
                    tick));
                economy.Emit(new PlayerAdminActionApplied(
                    detach.CommandId,
                    "detach",
                    detach.IssuedBy,
                    detach.PlayerId,
                    detach.Reason,
                    tick));
                return new { playerId = profile.PlayerId, detached = true };
            }

            case ForcePlayerContinuationCommand forceContinuation:
            {
                if (!playerRegistry.TryGet(forceContinuation.PlayerId, out var profile))
                    throw new InvalidOperationException("Player not found.");
                if (!Enum.TryParse<PlayerContinuationPolicy>(forceContinuation.Policy, ignoreCase: true, out var policy))
                    throw new InvalidOperationException("Unknown continuation policy.");

                profile.ContinuationPolicy = policy;
                profile.Observer = policy == PlayerContinuationPolicy.Observer;
                if (profile.ControlledGenos != Entity.Null && world.IsAlive(profile.ControlledGenos) &&
                    world.Has<PlayerControlled>(profile.ControlledGenos))
                {
                    world.Remove<PlayerControlled>(profile.ControlledGenos);
                }
                profile.LastGenosNetworkId = profile.ControlledGenos != Entity.Null &&
                                           world.IsAlive(profile.ControlledGenos)
                    ? GetNetworkId(world, profile.ControlledGenos)
                    : profile.LastGenosNetworkId;
                profile.ControlledGenos = Entity.Null;
                profile.AwaitingContinuation = true;
                economy!.Emit(new PlayerAdminActionApplied(
                    forceContinuation.CommandId,
                    "force-continuation",
                    forceContinuation.IssuedBy,
                    forceContinuation.PlayerId,
                    forceContinuation.Reason,
                    tick,
                    policy.ToString()));
                return new { playerId = profile.PlayerId, policy = policy.ToString(), awaiting = true };
            }

            default:
                throw new InvalidOperationException("Unknown admin command.");
        }
    }
}
