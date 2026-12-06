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

/// <summary>The entities work hangs off: companies, offices, postings and schools.</summary>
internal sealed class RestoreOrganisations : RestoreStep
{
    public RestoreOrganisations(SimulationEngine engine, RestoredWorld restored) : base(engine, restored)
    {
    }

    /// <summary>Applies this step; the caller holds the world write lock.</summary>
    public void Apply()
    {
        var state = Restored.State;
        var entities = Restored.Entities;
        var networkIds = Restored.NetworkIds;
        var genosEntities = Restored.Genoses;
        var companyEntities = Restored.Companies;
        var officeEntities = Restored.Offices;
        var postingEntities = Restored.Postings;
        var schoolEntities = Restored.Schools;


        foreach (var company in entities.Companies)
        {
            var entity = world!.Create(new CompanyName(company.Name));
            var networkId = new NetworkId(company.NetworkId);
            world.Add(entity, networkId);
            networkIds.AllocateWithValue(entity, networkId);
            companyEntities[company.NetworkId] = entity;

            var account = CompanyAccount.Create(new Money(company.BalanceCents), company.StateChangedTick);
            account.ReservedForPayroll = new Money(company.ReservedCents);
            account.RevenueLastCycle = new Money(company.RevenueLastCycleCents);
            account.WagesLastCycle = new Money(company.WagesLastCycleCents);
            account.CostsLastCycle = new Money(company.CostsLastCycleCents);
            account.InterestPaidLastCycle = new Money(company.InterestPaidLastCycleCents);
            account.RevenueThisCycle = new Money(company.RevenueThisCycleCents);
            account.WagesThisCycle = new Money(company.WagesThisCycleCents);
            account.CostsThisCycle = new Money(company.CostsThisCycleCents);
            account.InterestPaidThisCycle = new Money(company.InterestPaidThisCycleCents);
            account.Arrears = new Money(company.ArrearsCents);
            account.TaxArrears = new Money(company.TaxArrearsCents);
            account.LossCarryForward = new Money(company.LossCarryForwardCents);
            account.LossCarryForwardExpiresAtTick = company.LossCarryForwardExpiresAtTick;
            // P1g: the two the snapshot record never carried, so every load came back with them at zero.
            account.LastProfit = new Money(company.LastProfitCents);
            account.LastTaxPaid = new Money(company.LastTaxPaidCents);
            account.ArrearsCycles = company.ArrearsCycles;
            account.InsolventCycles = company.InsolventCycles;
            account.HiringFrozen = company.HiringFrozen;
            if (Enum.TryParse<CompanySolvency>(company.Solvency, out var solvency))
                account.State = solvency;
            world.Add(entity, account);
        }

        foreach (var office in entities.Offices)
        {
            if (!companyEntities.TryGetValue(office.CompanyNetworkId, out var company))
                continue;
            var entity = world!.Create(new Office(
                office.Name,
                company,
                office.Capacity,
                new Money(office.OperatingCostCents),
                office.SeatsUsed,
                office.IsClosed));
            var networkId = new NetworkId(office.NetworkId);
            world.Add(entity, networkId);
            networkIds.AllocateWithValue(entity, networkId);
            officeEntities[office.NetworkId] = entity;
        }

        foreach (var posting in entities.Postings)
        {
            if (!companyEntities.TryGetValue(posting.CompanyNetworkId, out var company))
                continue;
            if (!officeEntities.TryGetValue(posting.OfficeNetworkId, out var office))
                continue;

            var entity = world!.Create(new JobPosting(
                company,
                office,
                posting.Position,
                new Money(posting.SalaryCents),
                (Skill)posting.Requirements,
                posting.OpenSeats,
                posting.TotalSeats,
                posting.PostedAtTick,
                posting.IsClosed));
            var networkId = new NetworkId(posting.NetworkId);
            world.Add(entity, networkId);
            networkIds.AllocateWithValue(entity, networkId);
            postingEntities[posting.NetworkId] = entity;

            for (var i = 0; i < posting.OpenSeats; i++)
                world.Create(new OpenPosition(entity));
        }

        foreach (var school in state.Schools)
        {
            Entity owner = Entity.Null;
            if (school.OwnerNetworkId != 0)
                companyEntities.TryGetValue(school.OwnerNetworkId, out owner);

            var component = new Genelife.Components.Life.School(
                school.Name,
                school.District,
                school.Capacity,
                school.Quality,
                (Skill)school.Emphasis,
                new Money(school.MonthlyCostCents),
                owner)
            {
                Enrolled = school.Enrolled
            };
            var entity = world!.Create(component);
            var networkId = new NetworkId(school.NetworkId);
            world.Add(entity, networkId);
            networkIds.AllocateWithValue(entity, networkId);
            schoolEntities[school.NetworkId] = entity;
        }
    }
}
