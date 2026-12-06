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

/// <summary>Fiscal balances, the economy metric history and pending revenue.</summary>
internal sealed class RestoreFiscal : RestoreStep
{
    public RestoreFiscal(SimulationEngine engine, RestoredWorld restored) : base(engine, restored)
    {
    }

    /// <summary>Applies this step; the caller holds the world write lock.</summary>
    public void Apply()
    {
        var state = Restored.State;
        var companyEntities = Restored.Companies;

        economy!.Government.Balance = new Money(state.Fiscal.GovernmentBalanceCents);
        economy.Government.IncomeTaxCollected = new Money(state.Fiscal.IncomeTaxCollectedCents);
        economy.Government.CorporateTaxCollected = new Money(state.Fiscal.CorporateTaxCollectedCents);
        economy.Government.BenefitsPaid = new Money(state.Fiscal.BenefitsPaidCents);
        economy.Government.OfficeCostsCollected = new Money(state.Fiscal.OfficeCostsCollectedCents);
        economy.Pension.Balance = new Money(state.Fiscal.PensionBalanceCents);
        economy.Pension.ContributionsThisCycle = new Money(state.Fiscal.PensionContributionsCents);
        economy.Bank.Balance = new Money(state.Fiscal.BankBalanceCents);
        economy.Bank.InterestPool = new Money(state.Fiscal.BankInterestPoolCents);
        economy.WagesPaidThisYear = new Money(state.Fiscal.WagesPaidThisYearCents);
        economy.RevenueThisYear = new Money(state.Fiscal.RevenueThisYearCents);
        economy.TaxThisYear = new Money(state.Fiscal.TaxThisYearCents);
        economy.BasicIncomeThisYear = new Money(state.Fiscal.BasicIncomeThisYearCents);
        economy.ConsumptionThisYear = new Money(state.Fiscal.ConsumptionThisYearCents);
        economy.CompaniesFailedThisYear = state.Fiscal.CompaniesFailedThisYear;

        foreach (var snapshot in state.MetricHistory)
        {
            economy!.MetricHistory.Add(new Genelife.Economy.EconomySnapshot(
                snapshot.Tick,
                snapshot.Year,
                new Money(snapshot.HouseholdCashCents),
                new Money(snapshot.HouseholdSavingsCents),
                new Money(snapshot.CompanyCashCents),
                new Money(snapshot.CompanyDebtCents),
                new Money(snapshot.PensionFundCents),
                new Money(snapshot.GovernmentFundCents),
                new Money(snapshot.BankFundsCents),
                new Money(snapshot.TotalMoneySupplyCents),
                new Money(snapshot.WagesPaidCents),
                new Money(snapshot.RevenueCents),
                new Money(snapshot.TaxCents),
                new Money(snapshot.BasicIncomeCents),
                new Money(snapshot.ArrearsCents),
                snapshot.UnemploymentRate,
                snapshot.VacancyRate,
                snapshot.WageShare,
                snapshot.ProfitShare,
                snapshot.Gini,
                snapshot.HomelessHouseholds,
                snapshot.BankruptCompanies,
                snapshot.CompanyFailureRate));
        }

        foreach (var pending in state.PendingRevenue)
        {
            var amount = new Money(pending.AmountCents);
            if (companyEntities.TryGetValue(pending.CompanyNetworkId, out var company))
            {
                economy.BookRevenue(company, pending.Category, pending.GenosNetworkId, amount, pending.Tick);
            }
            else
            {
                economy.Government.Balance += amount;
            }
        }
    }
}
