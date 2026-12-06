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
/// The family admin commands.
/// Applies one command of its family; the caller holds the engine's write lock.
/// </summary>
internal sealed class AdminFamilyCommands : AdminCommandHandler
{
    public AdminFamilyCommands(SimulationEngine engine) : base(engine)
    {
    }

    /// <summary>Applies one command of this family.</summary>
    public object? Apply(World world, AdminCommand command)
    {
        var tick = this.tick;
        switch (command)
        {
            case ForcePartnershipCommand forcePartnership:
            {
                var first = ResolveGenos(world, forcePartnership.GenosAId);
                var second = ResolveGenos(world, forcePartnership.GenosBId);
                if (!forcePartnership.OverrideEligibility)
                {
                    var eligibility = EligibilityPolicy.Evaluate(
                        world, relationshipIndex, first, second, relationshipOptions);
                    if (!eligibility.Eligible)
                        throw new InvalidOperationException(
                            $"Pair is not eligible: {eligibility.Code} — {eligibility.Reason}");
                }

                if (!relationshipService!.TryCreatePair(
                        first, second, RelationshipKind.Partner,
                        RelationshipSource.Admin, tick, out _, out _, out var error))
                    throw new InvalidOperationException($"Cannot create partnership: {error}.");

                economy!.Emit(new PartnershipFormed(
                    forcePartnership.GenosAId, forcePartnership.GenosBId, 0, tick));
                EmitFamilyAdminAction(
                    forcePartnership, "force-partnership", forcePartnership.GenosAId, forcePartnership.GenosBId, 0);
                return new
                {
                    genosAId = forcePartnership.GenosAId,
                    genosBId = forcePartnership.GenosBId,
                    overrideEligibility = forcePartnership.OverrideEligibility
                };
            }

            case EndPartnershipCommand endPartnership:
            {
                var first = ResolveGenos(world, endPartnership.GenosAId);
                var second = ResolveGenos(world, endPartnership.GenosBId);
                if (!relationshipService!.EndPartnership(first, second, tick))
                    throw new InvalidOperationException("No active partnership exists for the pair.");

                economy!.Emit(new PartnershipEnded(
                    endPartnership.GenosAId, endPartnership.GenosBId, endPartnership.Reason, tick));
                EmitFamilyAdminAction(
                    endPartnership, "end-partnership", endPartnership.GenosAId, endPartnership.GenosBId, 0);
                return new { genosAId = endPartnership.GenosAId, genosBId = endPartnership.GenosBId };
            }

            case StartPregnancyCommand startPregnancy:
            {
                var carrying = ResolveGenos(world, startPregnancy.CarryingParentId);
                var other = ResolveGenos(world, startPregnancy.OtherParentId);
                var dueTick = tick + (long)reproductionOptions.PregnancyMonths * clock.TicksPerMonth;
                var health = world.Has<Health>(carrying)
                    ? (int)world.Get<Health>(carrying).Value
                    : 100;
                if (!pregnancyService!.TryStart(
                        carrying, other, tick, dueTick, health,
                        PregnancySource.Admin, reproductionOptions, out var pregnancy, out var error))
                    throw new InvalidOperationException($"Cannot start pregnancy: {error}.");

                var pregnancyId = GetNetworkId(world, pregnancy);
                economy!.Emit(new PregnancyStarted(
                    pregnancyId, startPregnancy.CarryingParentId, startPregnancy.OtherParentId,
                    tick, dueTick, tick, health));
                EmitFamilyAdminAction(
                    startPregnancy, "start-pregnancy", startPregnancy.CarryingParentId,
                    startPregnancy.OtherParentId, pregnancyId);
                return new { pregnancyId, dueTick };
            }

            case CancelPregnancyCommand cancelPregnancy:
            {
                if (!networkIds.TryGetEntity(new NetworkId(cancelPregnancy.PregnancyId), out var pregnancy) ||
                    !world.IsAlive(pregnancy) || !world.Has<Pregnancy>(pregnancy))
                    throw new InvalidOperationException("Pregnancy not found.");
                if (!pregnancyService!.Cancel(pregnancy, tick))
                    throw new InvalidOperationException("Pregnancy is already resolved.");

                economy!.Emit(new PregnancyCancelled(
                    cancelPregnancy.PregnancyId, cancelPregnancy.Reason, tick));
                EmitFamilyAdminAction(
                    cancelPregnancy, "cancel-pregnancy", cancelPregnancy.PregnancyId, 0, 0);
                return new { pregnancyId = cancelPregnancy.PregnancyId };
            }

            case AssignGuardianCommand assignGuardian:
            {
                var child = ResolveGenos(world, assignGuardian.ChildId);
                var guardian = ResolveGenos(world, assignGuardian.GuardianId);
                if (!guardianshipService!.AssignGuardian(
                        child, guardian, tick, assignGuardian.Reason, out var guardianError))
                    throw new InvalidOperationException($"Cannot assign guardian: {guardianError}.");

                EmitFamilyAdminAction(
                    assignGuardian, "assign-guardian", assignGuardian.ChildId, assignGuardian.GuardianId, 0);
                return new { childId = assignGuardian.ChildId, guardianId = assignGuardian.GuardianId };
            }

            case ReleaseTrustCommand releaseTrust:
            {
                if (!networkIds.TryGetEntity(new NetworkId(releaseTrust.TrustId), out var trust) ||
                    !world.IsAlive(trust) || !world.Has<TrustAccount>(trust))
                    throw new InvalidOperationException("Trust not found.");
                if (!trustService!.ReleaseNow(trust, releaseTrust.Reason, tick))
                    throw new InvalidOperationException("Trust could not be released.");

                EmitFamilyAdminAction(
                    releaseTrust, "release-trust", releaseTrust.TrustId, 0, 0);
                return new { trustId = releaseTrust.TrustId };
            }

            default:
                throw new InvalidOperationException("Unknown admin command.");
        }
    }
}
