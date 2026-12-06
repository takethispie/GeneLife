using Genelife.Api.Models;
using Genelife.Api.Persistence;
using Genelife.Values;

namespace Genelife.Api.Services;

/// <summary>
/// <b>The company family's load path</b> (P1g, <c>docs/plans/event-sourced-world-state.md</c> §5): the companies, the
/// offices they run, the postings they advertise, the applications they receive and the loans they owe, built from
/// <c>CompanyDocument</c>, <c>OfficeDocument</c>, <c>JobPostingDocument</c>, <c>JobApplicationDocument</c> and
/// <c>LoanDocument</c> alone.
///
/// <para>
/// <b>Nothing is read from the blob.</b> The snapshot's <c>Companies</c>, <c>Offices</c>, <c>Postings</c>,
/// <c>Applications</c> and <c>Loans</c> collections are still <b>written</b> (P2 removes them from the save schema) and
/// are <b>no longer read</b> at load: the only thing this load takes from them is the set of ids they think exist, and
/// an entity the blob lists without a document is a refusal, not a silent drop.
/// </para>
///
/// <para>
/// <b>What the guard refuses, by name.</b> An office whose company document is missing (the entity its
/// <c>Office.Company</c> points at would not exist); a posting whose office or company document is missing; an
/// application whose posting document is missing or whose applicant has no genos; a loan whose company document is
/// missing; and a company document written before P1g, whose account was never stated by any fact.
/// </para>
///
/// <para>
/// <b>Three values are derived here, on purpose</b> — <c>Office.SeatsUsed</c>, <c>JobPosting.IsClosed</c> and the
/// <c>OpenPosition</c> entities — and they are the ones the tick already recomputes rather than stores:
/// <c>OfficeSeatAccounting.RefreshUsedSeats</c> rewrites the seat count on every movement of a seat, every writer that
/// closes a posting closes it when its open seats reached zero, and the seat entities are created one per open seat by
/// the restore itself.
/// </para>
/// </summary>
public sealed partial class WorldRestoreService
{
    /// <summary>
    /// Builds the companies the engine restores, from <see cref="CompanyDocument"/> alone (P1g). The snapshot supplies
    /// nothing here except the set of ids it thinks exist.
    ///
    /// <para>
    /// <b>The direction is one-way now.</b> Until P1g the loader refused a <i>document</i> the snapshot had no record
    /// of, because the document carried no cycle counters, loss carry-forward or arrears history and the blob had to
    /// supply them. The company fold writes all of them now, so a document is a complete company, and a company a
    /// document states is a company the world has.
    /// </para>
    /// </summary>
    private static List<PersistedCompany> BuildCompanies(
        PersistedWorldState snapshot,
        IReadOnlyDictionary<long, CompanyDocument> documents)
    {
        var companies = new List<PersistedCompany>(documents.Count);

        foreach (var document in documents.Values.OrderBy(document => document.NetworkId))
        {
            var entity = DescribeCompany(document.NetworkId, document.Name);

            if (document.NetworkId == 0)
            {
                throw new WorldLoadCoverageException(
                    "company", entity, "NetworkId", "its projection document carries no network id");
            }

            if (string.IsNullOrWhiteSpace(document.Name))
            {
                throw new WorldLoadCoverageException(
                    "company", entity, "CompanyName",
                    "its projection document carries no name, and company_created always states one");
            }

            if (!document.HasAccount)
            {
                throw new WorldLoadCoverageException(
                    "company", entity, "CompanyAccount",
                    "its projection document has no account, so it was written before P1g (by the world save's " +
                    "read-model refresh rather than by the company fold): its cycle counters, arrears history and loss " +
                    "carry-forward were never stated by a fact, and the trade every P1 family makes is that a world " +
                    "saved before it is regenerated, not loaded with an empty account");
            }

            companies.Add(new PersistedCompany
            {
                NetworkId = (ulong)document.NetworkId,
                Name = document.Name,
                HasAccount = true,

                // money: the document keeps the company read model's unit convention, the account is integer cents
                BalanceCents = Cents(document.Balance),
                ReservedCents = Cents(document.ReservedForPayroll),
                RevenueLastCycleCents = Cents(document.RevenueLastCycle),
                WagesLastCycleCents = Cents(document.WagesLastCycle),
                CostsLastCycleCents = Cents(document.CostsLastCycle),
                InterestPaidLastCycleCents = Cents(document.InterestPaidLastCycle),
                RevenueThisCycleCents = Cents(document.RevenueThisCycle),
                WagesThisCycleCents = Cents(document.WagesThisCycle),
                CostsThisCycleCents = Cents(document.CostsThisCycle),
                InterestPaidThisCycleCents = Cents(document.InterestPaidThisCycle),
                ArrearsCents = Cents(document.Arrears),
                TaxArrearsCents = Cents(document.TaxArrears),
                LossCarryForwardCents = Cents(document.LossCarryForward),
                LossCarryForwardExpiresAtTick = document.LossCarryForwardExpiresAtTick,
                LastProfitCents = Cents(document.LastProfit),
                LastTaxPaidCents = Cents(document.LastTaxPaid),

                Solvency = string.IsNullOrWhiteSpace(document.Solvency) ? "Healthy" : document.Solvency,
                StateChangedTick = document.StateChangedAtTick,
                ArrearsCycles = document.ArrearsCycles,
                InsolventCycles = document.InsolventCycles,
                HiringFrozen = document.HiringFrozen
            });
        }

        foreach (var record in snapshot.Companies)
        {
            if (documents.ContainsKey((long)record.NetworkId))
                continue;

            throw new WorldLoadCoverageException(
                "company",
                DescribeCompany((long)record.NetworkId, record.Name),
                "every component",
                "the world snapshot lists this company and the projection has no CompanyDocument for it. Since P1g " +
                "a company is loaded from its document alone — the snapshot is written but not read — so a company " +
                "with no document cannot be built at all");
        }

        return companies;
    }

    /// <summary>
    /// Builds the offices, postings and applications the engine restores, from their documents alone (P1g), keeping a
    /// posting document's <c>IsClosed</c> out of the answer on purpose: a posting with no open seat is closed, which
    /// is the same test every use site makes.
    /// </summary>
    /// <returns>The three collections, and how many office seat counts were derived rather than read.</returns>
    private static (List<PersistedOffice> Offices, List<PersistedPosting> Postings,
        List<PersistedApplication> Applications, int DerivedSeats) BuildOrganisations(
        PersistedWorldState snapshot,
        IReadOnlyList<OfficeDocument> officeDocuments,
        IReadOnlyList<JobPostingDocument> postingDocuments,
        IReadOnlyList<JobApplicationDocument> applicationDocuments,
        IReadOnlyList<PersistedGenos> genoses,
        IReadOnlyDictionary<long, CompanyDocument> companies,
        List<string> notes)
    {
        var officesById = IndexByNetworkId(officeDocuments, document => document.NetworkId, notes, "OfficeDocument");
        var postingsById =
            IndexByNetworkId(postingDocuments, document => document.NetworkId, notes, "JobPostingDocument");

        // ---- employees per office, from the genos documents the employee component loads out of -------------
        var employeesByOffice = new Dictionary<long, int>();
        foreach (var genos in genoses)
        {
            // The same predicate RestoreGenoses applies before it adds an Employee: an employer that is a company
            // the load has, a salary, and an office that resolves.
            if (genos.EmployerNetworkId == 0 || genos.SalaryCents <= 0)
                continue;
            if (!companies.ContainsKey((long)genos.EmployerNetworkId))
                continue;
            if (genos.OfficeNetworkId == 0)
                continue;

            var office = (long)genos.OfficeNetworkId;
            employeesByOffice[office] = employeesByOffice.GetValueOrDefault(office) + 1;
        }

        // ---- open seats per office, from the posting documents ----------------------------------------------
        var openSeatsByOffice = new Dictionary<long, int>();
        foreach (var posting in postingsById.Values)
        {
            if (posting.OpenSeats <= 0)
                continue;

            openSeatsByOffice[posting.OfficeNetworkId] =
                openSeatsByOffice.GetValueOrDefault(posting.OfficeNetworkId) + posting.OpenSeats;
        }

        // ---- offices ---------------------------------------------------------------------------------------
        var offices = new List<PersistedOffice>(officesById.Count);
        foreach (var document in officesById.Values.OrderBy(document => document.NetworkId))
        {
            var entity = DescribeOffice(document.NetworkId, document.Name);

            if (document.NetworkId == 0)
            {
                throw new WorldLoadCoverageException(
                    "office", entity, "NetworkId", "its projection document carries no network id");
            }

            if (document.CompanyNetworkId == 0)
            {
                throw new WorldLoadCoverageException(
                    "office", entity, "Office.Company",
                    "its projection document names no company, so the entity its `Company` reference needs cannot be " +
                    "resolved");
            }

            if (!companies.ContainsKey(document.CompanyNetworkId))
            {
                throw new WorldLoadCoverageException(
                    "office", entity, "Office.Company",
                    $"its company #{document.CompanyNetworkId} has no CompanyDocument, so the company entity the " +
                    "office belongs to cannot be built — office_created always names one");
            }

            if (string.IsNullOrWhiteSpace(document.Name))
            {
                throw new WorldLoadCoverageException(
                    "office", entity, "Office.OfficeName",
                    "its projection document carries no name, and office_created always states one");
            }

            offices.Add(new PersistedOffice
            {
                NetworkId = (ulong)document.NetworkId,
                CompanyNetworkId = (ulong)document.CompanyNetworkId,
                Name = document.Name,
                Capacity = document.Capacity,
                OperatingCostCents = document.OperatingCostCents,
                IsClosed = document.IsClosed,

                // derived: OfficeSeatAccounting.UsedSeats = the office's employees + its postings' open seats
                SeatsUsed = employeesByOffice.GetValueOrDefault(document.NetworkId)
                            + openSeatsByOffice.GetValueOrDefault(document.NetworkId)
            });
        }

        foreach (var record in snapshot.Offices)
        {
            if (officesById.ContainsKey((long)record.NetworkId))
                continue;

            throw new WorldLoadCoverageException(
                "office",
                DescribeOffice((long)record.NetworkId, record.Name),
                "every component",
                "the world snapshot lists this office and the projection has no OfficeDocument for it. Since P1g an " +
                "office is loaded from its document alone — the snapshot is written but not read — so an office with " +
                "no document cannot be built at all");
        }

        // ---- postings --------------------------------------------------------------------------------------
        var postings = new List<PersistedPosting>(postingsById.Count);
        foreach (var document in postingsById.Values.OrderBy(document => document.NetworkId))
        {
            var entity = DescribePosting(document.NetworkId, document.Position);

            if (document.NetworkId == 0)
            {
                throw new WorldLoadCoverageException(
                    "job posting", entity, "NetworkId", "its projection document carries no network id");
            }

            if (document.CompanyNetworkId == 0 || !companies.ContainsKey(document.CompanyNetworkId))
            {
                throw new WorldLoadCoverageException(
                    "job posting", entity, "JobPosting.Company",
                    $"it names company #{document.CompanyNetworkId} and the projection has no CompanyDocument for " +
                    "it, so the company the posting belongs to cannot be built");
            }

            if (document.OfficeNetworkId == 0 || !officesById.ContainsKey(document.OfficeNetworkId))
            {
                throw new WorldLoadCoverageException(
                    "job posting", entity, "JobPosting.Office",
                    $"it names office #{document.OfficeNetworkId} and the projection has no OfficeDocument for it, " +
                    "so the office the posting is advertised from cannot be built");
            }

            if (string.IsNullOrWhiteSpace(document.Position))
            {
                throw new WorldLoadCoverageException(
                    "job posting", entity, "JobPosting.Position",
                    "its projection document carries no position, and job_posting_opened always states one");
            }

            postings.Add(new PersistedPosting
            {
                NetworkId = (ulong)document.NetworkId,
                CompanyNetworkId = (ulong)document.CompanyNetworkId,
                OfficeNetworkId = (ulong)document.OfficeNetworkId,
                Position = document.Position,
                SalaryCents = document.SalaryCents,
                Requirements = document.Requirements,
                OpenSeats = document.OpenSeats,
                TotalSeats = document.TotalSeats,
                PostedAtTick = document.PostedAtTick,

                // derived: a posting with no open seat is closed, and the three writers that set the flag set it
                // exactly there; every use site tests the two together
                IsClosed = document.OpenSeats == 0
            });
        }

        foreach (var record in snapshot.Postings)
        {
            if (postingsById.ContainsKey((long)record.NetworkId))
                continue;

            throw new WorldLoadCoverageException(
                "job posting",
                DescribePosting((long)record.NetworkId, record.Position),
                "every component",
                "the world snapshot lists this posting and the projection has no JobPostingDocument for it. Since P1g " +
                "a posting is loaded from its document alone — the snapshot is written but not read — so a posting " +
                "with no document cannot be built at all (a destroyed posting is job_posting_closed with Removed, " +
                "and its document is deleted, not kept)");
        }

        // ---- applications ----------------------------------------------------------------------------------
        var applications = new List<PersistedApplication>(applicationDocuments.Count);
        foreach (var document in applicationDocuments.OrderBy(document => document.CreatedTick))
        {
            if (document.ApplicationId == Guid.Empty)
            {
                throw new WorldLoadCoverageException(
                    "job application", "(a document with no id)", "JobApplication.Id",
                    "an application document carries no application id, so no fact could have named it");
            }

            var described =
                $"#{document.ApplicationId} ({document.ApplicantNetworkId}→posting #{document.PostingNetworkId})";

            if (document.PostingNetworkId == 0 || !postingsById.ContainsKey(document.PostingNetworkId))
            {
                throw new WorldLoadCoverageException(
                    "job application", described, "JobApplication.JobPosting",
                    $"it names posting #{document.PostingNetworkId} and the projection has no JobPostingDocument for " +
                    "it, so the posting the application is for cannot be built");
            }

            if (document.ApplicantNetworkId == 0)
            {
                throw new WorldLoadCoverageException(
                    "job application", described, "JobApplication.Applicant",
                    "it names no applicant, and job_application_submitted always states one");
            }

            if (!HasGenos(genoses, document.ApplicantNetworkId))
            {
                throw new WorldLoadCoverageException(
                    "job application", described, "JobApplication.Applicant",
                    $"it names genos #{document.ApplicantNetworkId} and the load has no genos with that network id, " +
                    "so the applicant entity the application points at cannot be built");
            }

            if (document.CompanyNetworkId != 0 && !companies.ContainsKey(document.CompanyNetworkId))
            {
                throw new WorldLoadCoverageException(
                    "job application", described, "JobApplication.Company",
                    $"it names company #{document.CompanyNetworkId} and the projection has no CompanyDocument for it");
            }

            applications.Add(new PersistedApplication
            {
                Id = document.ApplicationId,
                ApplicantNetworkId = (ulong)document.ApplicantNetworkId,
                PostingNetworkId = (ulong)document.PostingNetworkId,
                CompanyNetworkId = (ulong)document.CompanyNetworkId,
                Position = document.Position,
                Status = string.IsNullOrWhiteSpace(document.Status) ? "Pending" : document.Status,
                MatchScore = document.MatchScore,
                ApplicationDate = document.ApplicationDate,
                CreatedTick = document.CreatedTick
            });
        }

        foreach (var record in snapshot.Applications)
        {
            if (applicationDocuments.Any(document => document.ApplicationId == record.Id))
                continue;

            throw new WorldLoadCoverageException(
                "job application",
                $"#{record.Id} ({record.ApplicantNetworkId}→posting #{record.PostingNetworkId})",
                "every component",
                "the world snapshot lists this application and the projection has no JobApplicationDocument for it. " +
                "Since P1g an application is loaded from its document alone — the snapshot is written but not read — " +
                "so an application with no document cannot be built at all (a swept application is " +
                "job_application_removed, and its document is deleted, not kept)");
        }

        return (offices, postings, applications, offices.Count);
    }

    /// <summary>
    /// Builds the loans the engine restores, from <see cref="LoanDocument"/> alone (P1g): the credit system services
    /// them through <c>LoanBook</c> every pay cycle, so a loan that came back without its cycles, its balance or its
    /// arrears state would be serviced from an invented one.
    /// </summary>
    private static List<PersistedLoan> BuildLoans(
        PersistedWorldState snapshot,
        IReadOnlyList<LoanDocument> documents,
        IReadOnlyDictionary<long, CompanyDocument> companies,
        List<string> notes)
    {
        var loansById = new Dictionary<long, LoanDocument>(documents.Count);
        foreach (var document in documents)
        {
            if (!loansById.TryAdd(document.LoanId, document))
                notes.Add($"LoanDocument: duplicate loan id #{document.LoanId}; the last document read wins");
        }

        var loans = new List<PersistedLoan>(loansById.Count);
        foreach (var document in loansById.Values.OrderBy(document => document.LoanId))
        {
            var entity = $"#{document.LoanId}";

            if (document.LoanId == 0)
            {
                throw new WorldLoadCoverageException(
                    "loan", entity, "Loan.LoanId", "its projection document carries no loan id");
            }

            if (document.CompanyNetworkId == 0 || !companies.ContainsKey(document.CompanyNetworkId))
            {
                throw new WorldLoadCoverageException(
                    "loan", entity, "Loan.Company",
                    $"it names company #{document.CompanyNetworkId} and the projection has no CompanyDocument for " +
                    "it, so the borrower the loan is serviced against cannot be built");
            }

            loans.Add(new PersistedLoan
            {
                LoanId = (ulong)document.LoanId,
                CompanyNetworkId = (ulong)document.CompanyNetworkId,
                PrincipalCents = document.PrincipalCents,
                OutstandingCents = document.OutstandingCents,
                AnnualRate = document.AnnualRate,
                TermCycles = document.TermCycles,
                CyclesRemaining = document.CyclesRemaining,
                PaymentPerCycleCents = document.PaymentPerCycleCents,
                State = string.IsNullOrWhiteSpace(document.State) ? "Active" : document.State,
                MissedPayments = document.MissedPayments,
                IssuedAtTick = document.IssuedAtTick
            });
        }

        foreach (var record in snapshot.Loans)
        {
            if (loansById.ContainsKey((long)record.LoanId))
                continue;

            throw new WorldLoadCoverageException(
                "loan",
                $"#{record.LoanId} (company #{record.CompanyNetworkId})",
                "every component",
                "the world snapshot lists this loan and the projection has no LoanDocument for it. Since P1g a loan " +
                "is loaded from its document alone — the snapshot is written but not read — so a loan with no " +
                "document cannot be built at all");
        }

        return loans;
    }

    private static bool HasGenos(IReadOnlyList<PersistedGenos> genoses, long networkId)
    {
        foreach (var genos in genoses)
        {
            if ((long)genos.NetworkId == networkId)
                return true;
        }

        return false;
    }

    /// <summary>The document's unit money as the account's integer cents (the two are exact inverses).</summary>
    private static long Cents(decimal units) => Money.FromUnits(units).Cents;

    private static string DescribeOffice(long networkId, string name) =>
        string.IsNullOrWhiteSpace(name) ? $"#{networkId}" : $"#{networkId} ({name})";

    private static string DescribePosting(long networkId, string position) =>
        string.IsNullOrWhiteSpace(position) ? $"#{networkId}" : $"#{networkId} ({position})";
}
