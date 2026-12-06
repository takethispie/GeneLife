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

/// <summary>Each genos's employment, unemployment and education, plus the company side of it: applications and loans.</summary>
internal sealed class RestoreGenosCareers : RestoreStep
{
    public RestoreGenosCareers(SimulationEngine engine, RestoredWorld restored) : base(engine, restored)
    {
    }

    /// <summary>Applies this step; the caller holds the world write lock.</summary>
    public void Apply()
    {
        var entities = Restored.Entities;
        var genosEntities = Restored.Genoses;
        var companyEntities = Restored.Companies;
        var postingEntities = Restored.Postings;

        foreach (var application in entities.Applications)
        {
            if (!genosEntities.TryGetValue(application.ApplicantNetworkId, out var applicant))
                continue;
            if (!postingEntities.TryGetValue(application.PostingNetworkId, out var posting))
                continue;
            companyEntities.TryGetValue(application.CompanyNetworkId, out var company);

            var component = new JobApplication(applicant, posting, application.Position, company, application.MatchScore, application.CreatedTick)
            {
                // P1g: the identity the application document is keyed by (the constructor mints a fresh one).
                Id = application.Id == Guid.Empty ? Guid.NewGuid() : application.Id,
                ApplicationDate = application.ApplicationDate,
                Status = Enum.TryParse<ApplicationStatus>(application.Status, out var status)
                    ? status
                    : ApplicationStatus.Pending
            };
            world!.Create(component);
        }

        foreach (var loan in entities.Loans)
        {
            if (!companyEntities.TryGetValue(loan.CompanyNetworkId, out var company))
                continue;
            var model = new Loan
            {
                LoanId = loan.LoanId,
                Company = company,
                CompanyNetworkId = loan.CompanyNetworkId,
                Principal = new Money(loan.PrincipalCents),
                Outstanding = new Money(loan.OutstandingCents),
                AnnualRate = loan.AnnualRate,
                TermCycles = loan.TermCycles,
                CyclesRemaining = loan.CyclesRemaining,
                PaymentPerCycle = new Money(loan.PaymentPerCycleCents),
                MissedPayments = loan.MissedPayments,
                IssuedAtTick = loan.IssuedAtTick,
                State = Enum.TryParse<LoanState>(loan.State, out var loanState)
                    ? loanState
                    : LoanState.Active
            };
            economy!.Loans.Add(model);
        }
    }
}
