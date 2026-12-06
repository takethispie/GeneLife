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
/// The AdminCommand dispatcher: it routes a command to the handler for its family. The engine's
/// drain loop owns the queue and takes the write lock around each call.
/// <para>
/// Assumes the caller holds the engine lock: every member is invoked from a
/// <c>SimulationEngine</c> lock scope, and no member of this class takes the lock itself.
/// </para>
/// </summary>
internal sealed class AdminCommandExecutor : AdminCommandHandler
{
    private readonly AdminPeopleCommands people;
    private readonly AdminPopulationCommands population;
    private readonly AdminPlayerCommands player;
    private readonly AdminCompanyCommands company;
    private readonly AdminHousingCommands housing;
    private readonly AdminMapCommands map;
    private readonly AdminFamilyCommands family;
    private readonly AdminConsumptionCommands consumption;

    public AdminCommandExecutor(SimulationEngine engine) : base(engine)
    {
        people = new AdminPeopleCommands(engine);
        population = new AdminPopulationCommands(engine);
        player = new AdminPlayerCommands(engine);
        company = new AdminCompanyCommands(engine);
        housing = new AdminHousingCommands(engine);
        map = new AdminMapCommands(engine);
        family = new AdminFamilyCommands(engine);
        consumption = new AdminConsumptionCommands(engine);
    }

    /// <summary>
    /// Routes one command to the handler for its family. A new command is a case in the family's
    /// handler plus its type in that family's row here — never another case in this file.
    /// </summary>
    public object? ExecuteAdminCommand(World world, AdminCommand command) => command switch
    {
        CreateGenosCommand or DeleteGenosCommand or SetGenosActionCommand or ForceStageCommand or GraduateGenosCommand or RetireGenosCommand or GrantCareCommand or PromoteGenosCommand or ForceDeathCommand or AdvanceAgeCommand => people.Apply(world, command),
        GeneratePopulationCommand or SetPopulationTargetCommand or SetBenefitEligibilityCommand or TopUpPensionFundCommand or PauseImmigrationCommand or TriggerImmigrationWaveCommand or SetEnrollmentCommand => population.Apply(world, command),
        SetPlayerContinuationCommand or DetachPlayerGenosCommand or ForcePlayerContinuationCommand => player.Apply(world, command),
        CreateCompanyCommand or CreateOfficeCommand or UpdateOfficeCommand or CloseOfficeCommand or OpenJobPostingCommand or CloseJobPostingCommand or UpdateJobPostingSalaryCommand or ResizeJobPostingCommand or InjectCapitalCommand or FireEmployeeCommand or ResignEmployeeCommand or IssueLoanCommand or RestructureCompanyCommand or LiquidateCompanyCommand => company.Apply(world, command),
        CreatePropertyCommand or UpdatePropertyCommand or UpdateHousingUnitCommand or RepairPropertyCommand or AssignHousingCommand or EvictHouseholdCommand or StartConstructionCommand or CancelConstructionCommand or SetRentIndexCommand or SpawnPopulationCommand or CreateHouseholdCommand or AddHouseholdMemberCommand or RemoveHouseholdMemberCommand or PurchaseHomeCommand or SellHomeCommand => housing.Apply(world, command),
        PlaceBuildingCommand or RelocateBuildingCommand or CreateSchoolCommand or UpdateSchoolCommand => map.Apply(world, command),
        ForcePartnershipCommand or EndPartnershipCommand or StartPregnancyCommand or CancelPregnancyCommand or AssignGuardianCommand or ReleaseTrustCommand => family.Apply(world, command),
        RestockStoreCommand or RepairUtilityNetworkCommand => consumption.Apply(world, command),
        _ => throw new InvalidOperationException("Unknown admin command."),
    };
}
