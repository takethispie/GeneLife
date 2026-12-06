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

/// <summary>The social fabric: relationships, pregnancies, trusts and state care.</summary>
internal sealed class RestoreSocial : RestoreStep
{
    public RestoreSocial(SimulationEngine engine, RestoredWorld restored) : base(engine, restored)
    {
    }

    /// <summary>Applies this step; the caller holds the world write lock.</summary>
    public void Apply()
    {
        var entities = Restored.Entities;
        var networkIds = Restored.NetworkIds;
        var genosEntities = Restored.Genoses;

        foreach (var persisted in entities.Relationships)
        {
            if (!genosEntities.TryGetValue(persisted.FromGenosNetworkId, out var from) ||
                !genosEntities.TryGetValue(persisted.ToGenosNetworkId, out var to))
            {
                // Legacy saves may contain edges whose endpoint was destroyed
                // before the old estate cleanup ran. Prune them instead of
                // blocking startup; unknown kinds/sources still fail below.
                continue;
            }
            if (!Enum.TryParse<RelationshipKind>(persisted.Kind, out var kind))
                throw new InvalidOperationException(
                    $"Relationship {persisted.NetworkId} has unknown kind '{persisted.Kind}'.");
            if (!Enum.TryParse<RelationshipSource>(persisted.Source, out var source))
                throw new InvalidOperationException(
                    $"Relationship {persisted.NetworkId} has unknown source '{persisted.Source}'.");

            var sinceTick = kind == RelationshipKind.ExPartner && persisted.EndedTick is { } endedTick
                ? endedTick
                : persisted.SinceTick;
            var edge = world!.Create(new Relationship
            {
                From = from,
                To = to,
                Kind = kind,
                Source = source,
                SinceTick = sinceTick
            });
            var relationshipNetworkId = new NetworkId(persisted.NetworkId);
            world.Add(edge, relationshipNetworkId);
            networkIds.AllocateWithValue(edge, relationshipNetworkId);
        }

        foreach (var persisted in entities.Pregnancies)
        {
            if (!Enum.TryParse<PregnancyStatus>(persisted.Status, out var status))
                throw new InvalidOperationException(
                    $"Pregnancy {persisted.NetworkId} has unknown status '{persisted.Status}'.");
            if (!Enum.TryParse<PregnancySource>(persisted.Source, out var source))
                throw new InvalidOperationException(
                    $"Pregnancy {persisted.NetworkId} has unknown source '{persisted.Source}'.");

            if (!genosEntities.TryGetValue(persisted.CarryingParentNetworkId, out var carrying) ||
                !genosEntities.TryGetValue(persisted.OtherParentNetworkId, out var other))
            {
                // Resolved pregnancies are retained as history. A parent may
                // legitimately have been destroyed since resolution, so drop
                // that history instead of making the whole save unrestorable.
                if (status is PregnancyStatus.Active or PregnancyStatus.ReadyToBirth)
                    throw new InvalidOperationException(
                        $"Active pregnancy {persisted.NetworkId} references a missing parent " +
                        $"({persisted.CarryingParentNetworkId}, {persisted.OtherParentNetworkId}).");
                continue;
            }

            var pregnancy = world!.Create(new Pregnancy
            {
                CarryingParent = carrying,
                OtherParent = other,
                ConceivedTick = persisted.ConceivedTick,
                DueTick = persisted.DueTick,
                RiskBasisPoints = persisted.RiskBasisPoints,
                HealthAtConception = persisted.HealthAtConception,
                Status = status,
                Source = source,
                LastProgressTick = persisted.LastProgressTick,
                ChildrenExpected = Math.Max(1, persisted.ChildrenExpected),
                Complications = persisted.Complications,
                CarePaid = new Money(persisted.CarePaidCents),
                CareArrears = new Money(persisted.CareArrearsCents),
                CareMonths = persisted.CareMonths,
                MissedCareMonths = persisted.MissedCareMonths,
                ResolvedTick = persisted.ResolvedTick
            });
            var pregnancyNetworkId = new NetworkId(persisted.NetworkId);
            world.Add(pregnancy, pregnancyNetworkId);
            networkIds.AllocateWithValue(pregnancy, pregnancyNetworkId);
        }

        foreach (var persisted in entities.Trusts)
        {
            if (!genosEntities.TryGetValue(persisted.BeneficiaryNetworkId, out var beneficiary))
                throw new InvalidOperationException(
                    $"Trust {persisted.NetworkId} references a missing beneficiary " +
                    $"{persisted.BeneficiaryNetworkId}.");
            Entity guardian = Entity.Null;
            if (persisted.GuardianNetworkId != 0 &&
                !genosEntities.TryGetValue(persisted.GuardianNetworkId, out guardian))
                throw new InvalidOperationException(
                    $"Trust {persisted.NetworkId} references a missing guardian " +
                    $"{persisted.GuardianNetworkId}.");

            var trust = world!.Create(new TrustAccount
            {
                Balance = new Money(persisted.BalanceCents),
                Beneficiary = beneficiary,
                Guardian = guardian,
                CreatedTick = persisted.CreatedTick,
                ReleaseAgeTicks = persisted.ReleaseAgeTicks,
                SourceGenosNetworkId = persisted.SourceGenosNetworkId
            });
            var trustNetworkId = new NetworkId(persisted.NetworkId);
            world.Add(trust, trustNetworkId);
            networkIds.AllocateWithValue(trust, trustNetworkId);
        }

        foreach (var persisted in entities.StateCare)
        {
            if (!genosEntities.TryGetValue(persisted.ChildNetworkId, out var child))
                throw new InvalidOperationException(
                    $"State care row references a missing child {persisted.ChildNetworkId}.");
            world!.Add(child, new StateCare
            {
                SinceTick = persisted.SinceTick,
                CaseWorker = Entity.Null,
                MonthlyCost = new Money(persisted.MonthlyCostCents)
            });
        }
    }
}
