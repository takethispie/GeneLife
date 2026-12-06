using Arch.Core;
using Genelife.Api.Auth;
using Genelife.Api.Handlers.Push;
using Genelife.Api.Hubs;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Messages.Events;
using Microsoft.AspNetCore.SignalR;

namespace Genelife.UnitTests.Api;

/// <summary>
/// Coverage for <see cref="CompanyStatePushHandler"/>, which both pushes company lifecycle
/// events into the company's SignalR room and keeps a connected player's company room
/// membership in step with their employment.
///
/// Neither the push nor group membership is observable from a SignalR client here, so the
/// handler is driven against stub <see cref="IHubClients"/>/<see cref="IGroupManager"/>
/// implementations. They share ONE ordered operation log, so the join-then-push (hire) and
/// push-then-leave (fire) ORDERING the merged handler guarantees is guarded too.
/// </summary>
public class CompanyStatePushHandlerTests : IDisposable
{
    private const ulong CompanyId = 42;
    private const ulong GenosId = 7;
    private const string PlayerId = "player-1";

    private readonly List<SimulationEngine> engines = [];

    public void Dispose()
    {
        foreach (var engine in engines)
            engine.Dispose();
    }

    // ----- push ------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task Hire_PushesEmployeeHiredToTheCompanyRoom()
    {
        var hub = new RecordingHub();
        var handler = Handler(hub, connections: ["conn-1"]);

        await handler.Handle(new EmployeeHired(CompanyId, GenosId, "Worker", 0));

        var send = Assert.Single(hub.Sends);
        Assert.Equal($"company:{CompanyId}", send.Group);
        Assert.Equal("EmployeeHired", send.Method);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task Fire_PushesEmployeeFiredToTheCompanyRoom()
    {
        var hub = new RecordingHub();
        var handler = Handler(hub, connections: ["conn-1"]);

        await handler.Handle(new EmployeeFired(CompanyId, GenosId));

        var send = Assert.Single(hub.Sends);
        Assert.Equal($"company:{CompanyId}", send.Group);
        Assert.Equal("EmployeeFired", send.Method);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task CompanyCreated_PushesToTheCompanyRoom()
    {
        var hub = new RecordingHub();
        var handler = Handler(hub, connections: []);

        await handler.Handle(new CompanyCreated(CompanyId, "Acme"));

        var send = Assert.Single(hub.Sends);
        Assert.Equal($"company:{CompanyId}", send.Group);
        Assert.Equal("CompanyCreated", send.Method);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task CompanyDeleted_PushesToTheCompanyRoom()
    {
        var hub = new RecordingHub();
        var handler = Handler(hub, connections: []);

        await handler.Handle(new CompanyDeleted(CompanyId));

        var send = Assert.Single(hub.Sends);
        Assert.Equal($"company:{CompanyId}", send.Group);
        Assert.Equal("CompanyDeleted", send.Method);
    }

    // ----- group membership ------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task Hire_AddsEveryConnectionOfThePlayerToTheCompanyRoom()
    {
        var hub = new RecordingHub();
        var handler = Handler(hub, connections: ["conn-1", "conn-2"]);

        await handler.Handle(new EmployeeHired(CompanyId, GenosId, "Worker", 0));

        var adds = hub.GroupCalls.Where(call => call.Added).ToList();
        Assert.Equal(2, adds.Count);
        Assert.All(adds, call => Assert.Equal($"company:{CompanyId}", call.Group));
        Assert.Equal(
            new[] { "conn-1", "conn-2" },
            adds.Select(call => call.Connection).OrderBy(connection => connection).ToArray());
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task Fire_RemovesEveryConnectionOfThePlayerFromTheCompanyRoom()
    {
        var hub = new RecordingHub();
        var handler = Handler(hub, connections: ["conn-1"]);

        await handler.Handle(new EmployeeFired(CompanyId, GenosId));

        var call = Assert.Single(hub.GroupCalls);
        Assert.False(call.Added, "a fire must REMOVE the company room");
        Assert.Equal($"company:{CompanyId}", call.Group);
        Assert.Equal("conn-1", call.Connection);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task Hire_ForAnNpc_JoinsNoRooms()
    {
        var hub = new RecordingHub();
        var handler = Handler(hub, connections: ["conn-1"], playerControlled: false);

        await handler.Handle(new EmployeeHired(CompanyId, GenosId, "Worker", 0));

        Assert.Empty(hub.GroupCalls);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task Hire_ForAPlayerWithNoConnections_JoinsNoRooms()
    {
        var hub = new RecordingHub();
        var handler = Handler(hub, connections: []);

        await handler.Handle(new EmployeeHired(CompanyId, GenosId, "Worker", 0));

        Assert.Empty(hub.GroupCalls);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task SwitchingEmployers_AddsTheNewRoomAndLeavesTheOldSubscription()
    {
        // Documented behaviour: a hire only ADDS. Switching employer therefore keeps a
        // stale subscription to the previous company (a stale subscription, not a lost
        // one - the player still receives their current employer's events). Guarded
        // here so the behaviour cannot change silently.
        var hub = new RecordingHub();
        var handler = Handler(hub, connections: ["conn-1"]);

        await handler.Handle(new EmployeeFired(CompanyId, GenosId));
        await handler.Handle(new EmployeeHired(99, GenosId, "Worker", 0));

        Assert.Equal(2, hub.GroupCalls.Count);
        Assert.False(hub.GroupCalls[0].Added);
        Assert.Equal($"company:{CompanyId}", hub.GroupCalls[0].Group);
        Assert.True(hub.GroupCalls[1].Added);
        Assert.Equal("company:99", hub.GroupCalls[1].Group);
    }

    // ----- ordering: the merged handler must keep these atomic and in this order ---------------

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task Hire_JoinsTheCompanyRoomBeforePushing()
    {
        // The new employee must already be in the room when their own EmployeeHired is pushed.
        var hub = new RecordingHub();
        var handler = Handler(hub, connections: ["conn-1"]);

        await handler.Handle(new EmployeeHired(CompanyId, GenosId, "Worker", 0));

        Assert.Equal(
            new[] { $"group+:conn-1:company:{CompanyId}", $"send:company:{CompanyId}:EmployeeHired" },
            hub.Ops);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public async Task Fire_PushesBeforeLeavingTheCompanyRoom()
    {
        // The departing employee must still be in the room when their own EmployeeFired is pushed.
        var hub = new RecordingHub();
        var handler = Handler(hub, connections: ["conn-1"]);

        await handler.Handle(new EmployeeFired(CompanyId, GenosId));

        Assert.Equal(
            new[] { $"send:company:{CompanyId}:EmployeeFired", $"group-:conn-1:company:{CompanyId}" },
            hub.Ops);
    }

    // ----- helpers ---------------------------------------------------------------------------

    private CompanyStatePushHandler Handler(
        RecordingHub hub,
        IReadOnlyList<string> connections,
        bool playerControlled = true)
    {
        var registry = new StubRegistry();
        foreach (var connection in connections)
            registry.Register(connection, PlayerId);

        var engine = new SimulationEngine();
        engines.Add(engine);
        engine.Initialize();
        engine.ExecuteWithWorld(world =>
        {
            if (playerControlled)
                world.Create(new NetworkId(GenosId), new PlayerControlled(PlayerId));
            else
                world.Create(new NetworkId(GenosId));
            return 0;
        });

        return new CompanyStatePushHandler(hub, registry, engine);
    }

    /// <summary>
    /// A hub context whose group manager and clients share one ordered operation log, so the
    /// relative order of a group change and a push is assertable.
    /// </summary>
    private sealed class RecordingHub : IHubContext<WorldHub>, IGroupManager
    {
        public RecordingHub() => Clients = new RecordingClients(this);

        public List<GroupCall> GroupCalls { get; } = [];

        public List<Send> Sends { get; } = [];

        /// <summary>Ordered log of every group add/remove and every send, e.g. "send:company:42:EmployeeHired".</summary>
        public List<string> Ops { get; } = [];

        public IGroupManager Groups => this;

        public IHubClients Clients { get; }

        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            GroupCalls.Add(new GroupCall(connectionId, groupName, Added: true));
            Ops.Add($"group+:{connectionId}:{groupName}");
            return Task.CompletedTask;
        }

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            GroupCalls.Add(new GroupCall(connectionId, groupName, Added: false));
            Ops.Add($"group-:{connectionId}:{groupName}");
            return Task.CompletedTask;
        }

        internal void RecordSend(string group, string method)
        {
            Sends.Add(new Send(group, method));
            Ops.Add($"send:{group}:{method}");
        }

        public readonly record struct GroupCall(string Connection, string Group, bool Added);

        public readonly record struct Send(string Group, string Method);
    }

    private sealed class RecordingClients(RecordingHub hub) : IHubClients
    {
        public IClientProxy Group(string groupName) => new RecordingProxy(hub, groupName);

        public IClientProxy All => throw new NotSupportedException("the handler only sends to a named group");

        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();

        public IClientProxy Client(string connectionId) => throw new NotSupportedException();

        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();

        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();

        public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();

        public IClientProxy User(string userId) => throw new NotSupportedException();

        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();
    }

    private sealed class RecordingProxy(RecordingHub hub, string group) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            hub.RecordSend(group, method);
            return Task.CompletedTask;
        }
    }

    private sealed class StubRegistry : IConnectionRegistry
    {
        private readonly Dictionary<string, string> byConnection = [];

        public void Register(string connectionId, string playerId) => byConnection[connectionId] = playerId;

        public bool TryUnregister(string connectionId, out string? playerId) =>
            byConnection.Remove(connectionId, out playerId);

        public bool TryGetPlayerId(string connectionId, out string? playerId) =>
            byConnection.TryGetValue(connectionId, out playerId);

        public IReadOnlyCollection<string> GetConnections(string playerId) =>
            byConnection.Where(pair => pair.Value == playerId).Select(pair => pair.Key).ToList();

        public IReadOnlyCollection<string> GetPlayerIds() =>
            byConnection.Values.Distinct().ToList();

        public IReadOnlyCollection<string> GetConnectionIds() =>
            byConnection.Keys.ToList();
    }
}
