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
/// The day-ribbon read models: the schedule's scheduled, committed and recorded
/// lanes, and one genos's day-scoped action ledger.
/// <para>
/// Assumes the caller holds the engine lock: every member is invoked from a
/// <c>SimulationEngine</c> lock scope, and this class never takes the lock itself.
/// </para>
/// </summary>
internal sealed class DayTimelineQueries
{
    private readonly SimulationEngine engine;

    public DayTimelineQueries(SimulationEngine engine) => this.engine = engine;

    // The schedule log and the per-genos action ledger are the only state read here; both are
    // process-memory stores the engine owns and clears with the world.
    private ScheduleEventLog scheduleLog => engine.ScheduleLogUnlocked;
    private GenosActionLedgerStore actionLedgers => engine.ActionLedgersUnlocked;
    private World? world => engine.WorldUnlocked;
    private SimulationClock clock => engine.ClockState;
    private long tick => engine.TickUnlocked;
    private NetworkIdRegistry networkIds => engine.NetworkIdsUnlocked;
    private EconomyContext? economy => engine.EconomyUnlocked;
    private bool isRunning => engine.IsRunningUnlocked;

    /// <summary>
    /// Builds the day-ribbon schedule read model (GDD ch.07 §7.4 item 4; ch.08 §8.5(4)): three lanes —
    /// committed / scheduled / recorded — over the current in-game day. It is a READ over commitments
    /// the simulation already makes (live actions, the venue/clock cadence, the outbound event
    /// channel). No parallel persistence and no prediction.
    /// </summary>
    public ScheduleStatus BuildSchedule()
    {
        var ticksPerDay = Math.Max(1, clock.TicksPerDay);
        var from = FloorToDayStart(tick, ticksPerDay);
        var schedule = new ScheduleStatus
        {
            AsOfTick = tick,
            FromTick = from,
            ToTick = from + ticksPerDay,
            TicksPerDay = ticksPerDay,
        };

        if (!isRunning || world is null)
            return schedule;

        BuildScheduledLane(world, from, schedule);
        BuildCommittedLane(world, tick, schedule);
        BuildRecordedLane(tick, from, schedule);
        return schedule;
    }

    /// <summary>
    /// Scheduled lane: the recurring windows the systems will actually read this day — venue/office/
    /// school/civic open ticks (GDD ch.08 §8.5(4)), plus a payday or rent-due boundary when one falls
    /// inside the window. One block per venue KIND present, so a world with no venues produces an EMPTY
    /// lane and the client's no-source state stays reachable. This is the schedule grid the simulation
    /// executes, not a prediction of an outcome.
    /// </summary>
    public void BuildScheduledLane(World currentWorld, long from, ScheduleStatus schedule)
    {
        var ticksPerDay = schedule.TicksPerDay;

        // Open windows are stated as a tick-of-day, so the earliest open for each kind is the window.
        var openFrom = new Dictionary<SocialVenueKind, long>();
        var venueQuery = new QueryDescription().WithAll<SocialVenue>();
        currentWorld.Query(in venueQuery, (ref SocialVenue venue) =>
        {
            if (venue.Closed)
                return;
            var open = PositiveModulo(venue.OpenFromTick, ticksPerDay);
            if (!openFrom.TryGetValue(venue.Kind, out var current) || open < current)
                openFrom[venue.Kind] = open;
        });

        foreach (var pair in openFrom.OrderBy(entry => (int)entry.Key))
        {
            schedule.Scheduled.Add(new ScheduleBlockStatus
            {
                State = ScheduleStates.Scheduled,
                Code = "venue:" + VenueCode(pair.Key),
                Fact = pair.Value,
                SinceTick = from + pair.Value,
            });
        }

        var payday = clock.NextPayCycleBoundary(schedule.AsOfTick);
        if (payday > schedule.AsOfTick && payday < schedule.ToTick)
            schedule.Scheduled.Add(new ScheduleBlockStatus
            {
                State = ScheduleStates.Scheduled,
                Code = "payday",
                Fact = payday,
                SinceTick = payday,
            });

        var rentDue = clock.NextMonthBoundary(schedule.AsOfTick);
        if (rentDue > schedule.AsOfTick && rentDue < schedule.ToTick)
            schedule.Scheduled.Add(new ScheduleBlockStatus
            {
                State = ScheduleStates.Scheduled,
                Code = "rent_due",
                Fact = rentDue,
                SinceTick = rentDue,
            });
    }

    /// <summary>
    /// Committed lane: the genoses' current action (GDD ch.08 §8.5(4)) — what is under way NOW and will
    /// run to completion. Aggregated per action kind (the town-level read the ribbon binds); <c>Fact</c>
    /// is the number of genoses in that action. Idle is not a commitment, so it is excluded and an
    /// all-idle world produces an EMPTY lane.
    /// </summary>
    public void BuildCommittedLane(World currentWorld, long tick, ScheduleStatus schedule)
    {
        var counts = new SortedDictionary<string, long>(StringComparer.Ordinal);
        var actionQuery = new QueryDescription().WithAll<CurrentAction>().WithNone<Dead>();
        currentWorld.Query(in actionQuery, (ref CurrentAction action) =>
        {
            if (action.Type == ActionType.Idle)
                return;
            var code = "action:" + action.Type.ToString().ToLowerInvariant();
            counts[code] = counts.GetValueOrDefault(code) + 1;
        });

        foreach (var pair in counts)
            schedule.Committed.Add(new ScheduleBlockStatus
            {
                State = ScheduleStates.Committed,
                Code = pair.Key,
                Fact = pair.Value,
                SinceTick = tick,
            });
    }

    /// <summary>
    /// Recorded lane: a bounded history of intervals already finished this day (GDD ch.08 §8.5(4)),
    /// grouped by the structured event code. An empty history produces an EMPTY lane.
    /// </summary>
    public void BuildRecordedLane(long tick, long from, ScheduleStatus schedule)
    {
        var entries = scheduleLog.Between(from, tick);
        var groups = new SortedDictionary<string, (long Count, long First)>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            groups[entry.Code] = groups.TryGetValue(entry.Code, out var current)
                ? (current.Count + 1, current.First)
                : (1, entry.Tick);
        }

        foreach (var pair in groups)
            schedule.Recorded.Add(new ScheduleBlockStatus
            {
                State = ScheduleStates.Recorded,
                Code = pair.Key,
                Fact = pair.Value.Count,
                SinceTick = pair.Value.First,
            });
    }

    /// <summary>
    /// One genos' current-day action ledger - the ribbon's single timeline. Closed spans of the current
    /// in-game day sorted by start tick, plus the span in flight. All values are ticks; the client scales
    /// with <c>ticksPerDay</c>. A genos that has done nothing today yields <c>entries: []</c> and
    /// <c>current: null</c>: no span is invented to fill the strip.
    ///
    /// <para>Returns null when the world is not running or the genos is unknown to it, which the endpoint
    /// turns into a 404 rather than an empty-looking day.</para>
    /// </summary>
    public GenosDayStatus? BuildGenosDay(ulong networkId)
    {
        if (!isRunning || world is null)
            return null;

        var ticksPerDay = Math.Max(1, clock.TicksPerDay);
        var asOfTick = tick;
        var dayStartTick = FloorToDayStart(asOfTick, ticksPerDay);

        if (!actionLedgers.TryGet(networkId, out var ledger))
        {
            // The world knows this genos but nothing has been recorded yet. That is the honest
            // empty day (a world restored from a snapshot starts with empty ledgers, and a genos
            // that has stood still since the tick he appeared has no span): answer it, rather
            // than pretend the genos does not exist. An id the world has never seen stays a 404.
            if (!networkIds.TryGetEntity(new NetworkId(networkId), out var entity) ||
                !world.Has<CurrentAction>(entity))
            {
                return null;
            }

            return new GenosDayStatus
            {
                NetworkId = networkId,
                AsOfTick = asOfTick,
                DayStartTick = dayStartTick,
                TicksPerDay = ticksPerDay,
            };
        }

        var day = new GenosDayStatus
        {
            NetworkId = networkId,
            AsOfTick = asOfTick,
            DayStartTick = dayStartTick,
            TicksPerDay = ticksPerDay,
        };

        // A declared span whose end has already passed is NOT in flight: the ledger settles it on
        // the tick that ends it, so this only fires for a stale ledger (restored snapshot, or a
        // read that landed before the settle tick). A span that declared no duration
        // (ExpectedEndTick == StartTick) promises no end and is left alone.
        var declaredEndPassed = ledger.OpenExpectedEndTick > ledger.OpenStartTick &&
                                ledger.OpenExpectedEndTick <= asOfTick;

        if (ledger.HasOpen && !declaredEndPassed)
        {
            day.Current = new GenosDayCurrentAction
            {
                ActionType = ledger.OpenAction,
                StartTick = ledger.OpenStartTick,
                ExpectedEndTick = ledger.OpenExpectedEndTick,
            };
        }

        foreach (var entry in ledger.Closed)
        {
            // Pruning happens on the tick thread; this filter keeps the read honest if a boundary
            // landed between the last tick and this request.
            if (entry.StartTick < dayStartTick)
                continue;

            day.Entries.Add(new GenosDayAction
            {
                ActionType = entry.ActionType,
                StartTick = entry.StartTick,
                EndTick = entry.EndTick,
            });
        }

        day.Entries.Sort(static (left, right) => left.StartTick.CompareTo(right.StartTick));
        return day;
    }

    private static long FloorToDayStart(long tick, int ticksPerDay) =>
        tick - PositiveModulo(tick, ticksPerDay);

    private static long PositiveModulo(long value, int modulus)
    {
        var result = value % modulus;
        return result < 0 ? result + modulus : result;
    }

    private static string VenueCode(SocialVenueKind kind) => kind switch
    {
        SocialVenueKind.Cafe => "cafe",
        SocialVenueKind.Park => "park",
        SocialVenueKind.Civic => "civic",
        SocialVenueKind.OfficeLobby => "office",
        SocialVenueKind.SchoolYard => "school",
        _ => kind.ToString().ToLowerInvariant(),
    };
}
