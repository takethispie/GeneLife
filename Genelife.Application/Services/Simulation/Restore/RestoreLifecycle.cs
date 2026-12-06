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

/// <summary>Lifecycle state: stage migration, the estate and death queues, the life index, invariants and the housing verification.</summary>
internal sealed class RestoreLifecycle : RestoreStep
{
    public RestoreLifecycle(SimulationEngine engine, RestoredWorld restored) : base(engine, restored)
    {
    }

    /// <summary>Applies this step; the caller holds the world write lock.</summary>
    public void Apply()
    {
        var state = Restored.State;
        var entities = Restored.Entities;
        var genosEntities = Restored.Genoses;
        var unitEntities = Restored.Units;
        var householdEntities = Restored.Households;

        if (!state.LifecycleMigrated)
        {
            foreach (var genos in entities.Genoses)
            {
                if (!genosEntities.TryGetValue(genos.NetworkId, out var entity) || genos.IsDead)
                    continue;

                var stage = economy.Life.Policy.StageFor(genos.Age);
                if (stage != LifeStage.Work && world!.Has<Employee>(entity))
                {
                    LifeSystemHelpers.RemoveEmployment(
                        world,
                        employmentIndex!,
                        economy,
                        entity,
                        state.Tick);
                }

                if (stage != LifeStage.Work && world.Has<JobSeeker>(entity))
                    world.Remove<JobSeeker>(entity);
                if (stage != LifeStage.Work && world.Has<UnemploymentRecord>(entity))
                    world.Remove<UnemploymentRecord>(entity);

                if (stage is LifeStage.Retirement or LifeStage.Elderly &&
                    !world.Has<RetirementIncome>(entity))
                {
                    var account = world.Has<PensionAccount>(entity)
                        ? world.Get<PensionAccount>(entity)
                        : default;
                    var (pension, meansTested) = economy.Life.Pensions.EntitlementFor(
                        account,
                        economy.Life.Policy);
                    world.Add(entity, new RetirementIncome(
                        pension,
                        state.Tick,
                        meansTested ? "means-tested" : "statement",
                        meansTested));
                }

                if (stage == LifeStage.Work && !world.Has<Employee>(entity) &&
                    !world.Has<JobSeeker>(entity))
                {
                    var profile = world.Has<SkillProfile>(entity)
                        ? world.Get<SkillProfile>(entity)
                        : new SkillProfile();
                    world.Add(entity, new JobSeeker(
                        true,
                        profile.ToMask(),
                        economy.Life.Careers.SalaryForSkills(profile.Total)));
                }
            }
        }

        var estateRequests = new List<EstateRequest>();
        var queuedDeaths = new HashSet<ulong>();
        foreach (var row in entities.EstateQueue)
        {
            if (!genosEntities.TryGetValue(row.GenosNetworkId, out var deadGenos) ||
                !world!.IsAlive(deadGenos))
                continue;

            Entity household = Entity.Null;
            Entity unit = Entity.Null;
            Entity ownedUnit = Entity.Null;
            if (row.HouseholdNetworkId != 0)
                householdEntities.TryGetValue(row.HouseholdNetworkId, out household);
            if (row.UnitNetworkId != 0)
                unitEntities.TryGetValue(row.UnitNetworkId, out unit);
            if (row.OwnedUnitNetworkId != 0)
                unitEntities.TryGetValue(row.OwnedUnitNetworkId, out ownedUnit);

            var heirs = new List<Entity>();
            foreach (var heirId in row.Heirs)
            {
                if (genosEntities.TryGetValue(heirId, out var heir) && world.IsAlive(heir))
                    heirs.Add(heir);
            }

            estateRequests.Add(new EstateRequest
            {
                Genos = deadGenos,
                Household = household,
                Unit = unit,
                OwnedUnit = ownedUnit,
                Tick = row.Tick,
                Name = row.Name,
                GenosNetworkId = row.GenosNetworkId,
                Age = row.Age,
                Cause = Enum.TryParse<DeathCause>(row.Cause, out var estateCause)
                    ? estateCause
                    : DeathCause.Other,
                Heirs = heirs,
                HouseholdRentArrears = row.HouseholdRentArrears,
                HouseholdUtilityArrears = row.HouseholdUtilityArrears
            });
            queuedDeaths.Add(row.GenosNetworkId);
        }

        foreach (var genos in entities.Genoses.Where(genos => genos.IsDead))
        {
            if (queuedDeaths.Contains(genos.NetworkId) ||
                !genosEntities.TryGetValue(genos.NetworkId, out var deadGenos) ||
                !world!.IsAlive(deadGenos))
                continue;

            economy.Life.DeathQueue.Add(deadGenos);
        }

        if (economy.Life.DeathQueue.Count > 0)
            new DeathProcessingSystem(
                world!,
                economy,
                relationships: relationshipService,
                relationshipIndex: relationshipIndex,
                guardianship: guardianshipService,
                inheritanceOptions: inheritanceOptions,
                trusts: trustService,
                pregnancies: pregnancyService).Update(state.Tick);

        economy.Life.EstateQueue.AddRange(estateRequests);
        if (economy.Life.EstateQueue.Count > 0)
            new EstateSettlementSystem(
                world!,
                economy,
                relationshipIndex: relationshipIndex,
                relationshipService: relationshipService,
                inheritanceOptions: inheritanceOptions,
                trusts: trustService).Update(state.Tick);

        foreach (var genos in entities.Genoses.Where(genos => genos.IsDead))
        {
            if (genosEntities.TryGetValue(genos.NetworkId, out var deadGenos) && world!.IsAlive(deadGenos))
                economy.Life.QueueDestroy(deadGenos, state.Tick + 1);
        }

        economy.Life.Index.Rebuild(world!);

        if (state.LifecycleMigrated)
            new StageProgressionSystem(world!, economy).Update(state.Tick, clock);

        economy.Life.Index.Rebuild(world!);

        world!.Query(in new QueryDescription().WithAll<Alive, Lifecycle>().WithNone<Dead>(),
            (Entity entity, ref Alive alive, ref Lifecycle lifecycle) =>
            {
                if (lifecycle.Stage != economy.Life.Policy.StageFor(alive.Age))
                    throw new InvalidOperationException(
                        "Lifecycle restore mismatch for genos " +
                        $"{GetNetworkId(world!, entity)}: {lifecycle.Stage} at age {alive.Age}");
            });

        state.LifecycleMigrated = true;

        var lifecycleIssues = LifecycleInvariants.Verify(world!, economy.Life.Policy);
        if (lifecycleIssues.Count > 0)
            throw new InvalidOperationException("Lifecycle restore validation failed: " +
                                                string.Join("; ", lifecycleIssues));

        var issues = economy.Housing.Verify();
        if (issues.Count > 0)
            throw new InvalidOperationException(
                "Housing restore verification failed: " + string.Join("; ", issues.Take(10)));

        state.HousingMigrated = true;
    }
}
