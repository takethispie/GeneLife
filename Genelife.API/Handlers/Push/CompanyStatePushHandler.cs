using Arch.Core;
using Genelife.Api.Auth;
using Genelife.Api.Hubs;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Messages.Events;
using Microsoft.AspNetCore.SignalR;

namespace Genelife.Api.Handlers.Push;

/// <summary>
/// Pushes company lifecycle events to the company's SignalR room, and keeps a connected
/// player's company room membership in step with their employment.
/// </summary>
/// <remarks>
/// <para>
/// The push and the group-membership work for a hire/fire are ONE handler on purpose. They
/// used to live in two classes (<c>CompanyStatePushHandler</c> and
/// <c>EmploymentGroupPushHandler</c>), which Wolverine 6.x silently folds into a single
/// logical handler per shared message type - sharing one transaction, one error-handling
/// policy and one middleware pipeline. Wolverine 7.0 removes that folding, so leaving them
/// apart would silently change the transaction and error boundaries of
/// <see cref="EmployeeHired"/> and <see cref="EmployeeFired"/>. Merging them into one class
/// (the option the startup warning itself names) preserves today's atomic behaviour with no
/// dependency upgrade.
/// </para>
/// <para>
/// Ordering within each handler is deliberate: a hire joins the room BEFORE the push so the
/// new employee receives their own <c>EmployeeHired</c>; a fire pushes BEFORE leaving so the
/// departing employee still receives their own <c>EmployeeFired</c>.
/// </para>
/// <para>
/// A hire only ADDS the new company's group. Switching employers therefore leaves the player
/// subscribed to the previous company as well, because the previous employer is no longer
/// readable from the world at that point. That is a stale subscription, not a lost one: the
/// player still receives their current employer's events.
/// </para>
/// </remarks>
public class CompanyStatePushHandler
{
    private readonly IHubContext<WorldHub> hubContext;
    private readonly IConnectionRegistry registry;
    private readonly SimulationEngine engine;

    public CompanyStatePushHandler(
        IHubContext<WorldHub> hubContext,
        IConnectionRegistry registry,
        SimulationEngine engine)
    {
        this.hubContext = hubContext;
        this.registry = registry;
        this.engine = engine;
    }

    public async Task Handle(CompanyCreated @event)
    {
        await hubContext.Clients.Group($"company:{@event.NetworkId}").SendAsync("CompanyCreated", new
        {
            @event.NetworkId,
            @event.Name
        });
    }

    public async Task Handle(EmployeeHired @event)
    {
        // Join first: the new employee must receive their own EmployeeHired event.
        await JoinCompanyGroup(@event.GenosId, @event.CompanyId);
        await hubContext.Clients.Group($"company:{@event.CompanyId}").SendAsync("EmployeeHired", new
        {
            @event.CompanyId,
            @event.GenosId,
            @event.Position,
            @event.SalaryCents
        });
    }

    public async Task Handle(EmployeeFired @event)
    {
        // Push first: the departing employee must still receive their own EmployeeFired event.
        await hubContext.Clients.Group($"company:{@event.CompanyId}").SendAsync("EmployeeFired", new
        {
            @event.CompanyId,
            @event.GenosId
        });
        await LeaveCompanyGroup(@event.GenosId, @event.CompanyId);
    }

    public async Task Handle(CompanyDeleted @event)
    {
        await hubContext.Clients.Group($"company:{@event.NetworkId}").SendAsync("CompanyDeleted", new
        {
            @event.NetworkId
        });
    }

    private async Task JoinCompanyGroup(ulong genosId, ulong companyId)
    {
        foreach (var connection in ConnectionsOf(genosId))
            await hubContext.Groups.AddToGroupAsync(connection, $"company:{companyId}");
    }

    private async Task LeaveCompanyGroup(ulong genosId, ulong companyId)
    {
        foreach (var connection in ConnectionsOf(genosId))
            await hubContext.Groups.RemoveFromGroupAsync(connection, $"company:{companyId}");
    }

    private IReadOnlyCollection<string> ConnectionsOf(ulong genosId)
    {
        var playerId = PlayerOf(genosId);
        return playerId is null ? Array.Empty<string>() : registry.GetConnections(playerId);
    }

    /// <summary>
    /// The player driving this genos, or null when it is an ordinary NPC. Resolved with a
    /// single world pass rather than by nesting engine lookups, which take the same lock.
    /// </summary>
    private string? PlayerOf(ulong genosId) =>
        engine.ExecuteWithWorld(world =>
        {
            var query = new QueryDescription().WithAll<NetworkId, PlayerControlled>();
            string? playerId = null;
            world.Query(in query, (ref NetworkId id, ref PlayerControlled controlled) =>
            {
                if (id.Value == genosId)
                    playerId = controlled.PlayerId;
            });
            return playerId;
        });
}
