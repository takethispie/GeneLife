namespace Genelife.Api.DTOs;

/// <summary>
/// One CLOSED action span of a genos' day, in ticks. Only spans that have already ended are entries:
/// the timeline never draws a span ahead of the present, so nothing here is an invented block.
/// </summary>
public sealed class GenosDayAction
{
    /// <summary>
    /// The client-facing action kind — <c>idle</c> / <c>sleep</c> / <c>shower</c> / <c>eat</c> /
    /// <c>toilet</c> / <c>work</c> / <c>study</c>. A stable vocabulary, never prose.
    /// </summary>
    public string ActionType { get; set; } = string.Empty;

    /// <summary>The tick the action began.</summary>
    public long StartTick { get; set; }

    /// <summary>The tick the action ended (inclusive of the duration it ran).</summary>
    public long EndTick { get; set; }
}

/// <summary>
/// The action in flight right now, if any. <see cref="ExpectedEndTick"/> is the tick the span is
/// expected to end; it equals <see cref="StartTick"/> when the action declares no duration, meaning
/// no forward span is promised — the client draws the block only up to <c>asOfTick</c>.
/// </summary>
public sealed class GenosDayCurrentAction
{
    /// <summary>Same vocabulary as <see cref="GenosDayAction.ActionType"/>.</summary>
    public string ActionType { get; set; } = string.Empty;

    /// <summary>The tick the current action began.</summary>
    public long StartTick { get; set; }

    /// <summary>The tick it is expected to end, or <see cref="StartTick"/> when unspecified.</summary>
    public long ExpectedEndTick { get; set; }
}

/// <summary>
/// One genos' current in-game day: what he did (closed spans) and what he is doing (the open span).
/// This is the whole data source for the day ribbon's single timeline — the client converts every
/// value with <see cref="TicksPerDay"/> and draws nothing outside it.
///
/// <para><b>Empty stays reachable.</b> A genos who has done nothing yet today is
/// <c>entries: []</c> with <c>current: null</c>; no span is invented to fill the strip.</para>
///
/// <para><b>Freshness.</b> <see cref="AsOfTick"/> is the tick the read was captured at, so a client can
/// tell a current payload from a stale one instead of rendering a plausible zero.</para>
/// </summary>
public sealed class GenosDayStatus
{
    /// <summary>The genos this day belongs to.</summary>
    public ulong NetworkId { get; set; }

    /// <summary>The tick this read was captured at.</summary>
    public long AsOfTick { get; set; }

    /// <summary>The first tick of the current in-game day (<c>asOfTick - asOfTick % ticksPerDay</c>).</summary>
    public long DayStartTick { get; set; }

    /// <summary>The in-game day length in ticks (<c>SimulationClock.TicksPerDay</c>) — the client's scale.</summary>
    public int TicksPerDay { get; set; }

    /// <summary>The action in flight, or null when the genos is idle.</summary>
    public GenosDayCurrentAction? Current { get; set; }

    /// <summary>Closed actions of the current day, sorted by <see cref="GenosDayAction.StartTick"/>.</summary>
    public List<GenosDayAction> Entries { get; set; } = new();
}
