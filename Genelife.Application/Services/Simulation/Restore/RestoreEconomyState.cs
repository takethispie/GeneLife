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

/// <summary>The economy's migration state and queues: housing migration flag, immigration, mortality log, lifecycle metrics.</summary>
internal sealed class RestoreEconomyState : RestoreStep
{
    public RestoreEconomyState(SimulationEngine engine, RestoredWorld restored) : base(engine, restored)
    {
    }

    /// <summary>Applies this step; the caller holds the world write lock.</summary>
    public void Apply()
    {
        var state = Restored.State;
        var entities = Restored.Entities;
        var networkIds = Restored.NetworkIds;

        if (!state.HousingMigrated && entities.Households.Count == 0)
        {
            var assigner = new HouseholdAssigner(world!, networkIds, economy);
            assigner.AssignExistingHomeless(state.RandomSeed, state.Tick);
        }

        economy.Life.Immigration.TargetPopulation = state.Immigration.TargetPopulation;
        economy.Life.Immigration.Enabled = state.Immigration.Enabled;
        economy.Life.ImmigrationState.ArrivalsThisYear = state.Immigration.ArrivalsThisYear;
        economy.Life.ImmigrationState.ArrivalBudget = state.Immigration.ArrivalBudget;
        economy.Life.ImmigrationState.Year = state.Immigration.Year;
        economy.Life.ImmigrationState.CancelledThisYear = state.Immigration.CancelledThisYear;
        economy.Life.ImmigrationState.Paused = state.Immigration.Paused;
        foreach (var pending in state.Immigration.Pending)
        {
            economy.Life.ImmigrationState.Pending.Add(new PendingArrival
            {
                Name = pending.Name,
                Age = pending.Age,
                QueuedTick = pending.QueuedTick,
                ExpiresTick = pending.ExpiresTick,
                Profile = new SkillProfile
                {
                    Programming = pending.SkillProgramming,
                    Art = pending.SkillArt,
                    Cooking = pending.SkillCooking,
                    Medical = pending.SkillMedical,
                    Engineering = pending.SkillEngineering,
                    Sales = pending.SkillSales
                }
            });
        }

        foreach (var row in state.MortalityLog)
        {
            economy.Life.MortalityLog.Add(new MortalityRecord(
                row.Tick,
                row.GenosNetworkId,
                row.Name,
                row.Age,
                Enum.TryParse<DeathCause>(row.Cause, out var deathCause) ? deathCause : DeathCause.Other,
                row.Wealth));
        }

        foreach (var row in state.LifecycleMetricHistory)
        {
            economy.Life.MetricHistory.Add(new PopulationSnapshot(
                row.Tick,
                row.Year,
                row.Total,
                row.Education,
                row.Work,
                row.Retirement,
                row.Elderly,
                row.StudentsEnrolled,
                row.GraduatesThisYear,
                row.Employed,
                row.Unemployed,
                row.RetiredThisYear,
                row.DeathsThisYear,
                row.ArrivalsThisYear,
                row.AverageAge,
                row.MedianAge,
                row.AverageHealth,
                row.AverageAgeAtDeath,
                row.LifeExpectancy,
                row.PensionReplacementRate,
                row.PensionFundingRatio,
                row.WorkingAgeShare,
                row.OldAgeDependencyRatio,
                row.PyramidBuckets,
                row.DeathCauses.Select(cause => new DeathCauseCount(cause.Cause, cause.Count)).ToList(),
                row.BirthsThisYear,
                row.BirthRate,
                row.NaturalChange,
                row.NetMigration,
                row.ReplacementRate,
                row.Children,
                row.ChildrenUnderSchoolAge,
                row.AverageHouseholdSize,
                row.Orphans,
                row.StateCareChildren,
                row.GuardianCoverage,
                new Money(row.MinorTrustTotalCents),
                new Money(row.InheritancePaidCents),
                new Money(row.TrustReleasedCents)));
        }
    }
}
