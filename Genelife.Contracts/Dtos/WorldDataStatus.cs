using System.Text.Json.Serialization;

namespace Genelife.Api.DTOs;

public sealed class WorldDataStatus
{
    public long Tick { get; set; }
    public int Year { get; set; }
    public int Month { get; set; }

    /// <summary>
    /// The in-game day of the month, 1..days-in-month — published so the HUD clock can print the day
    /// number without restating the calendar's month length (item 43: "show day number only").
    /// <b>Additive and optional</b>, like every other field here: an old client ignores it, and the
    /// player's redacted copy keeps it (a day is town time, not money).
    /// </summary>
    public int Day { get; set; }
    public bool IsRunning { get; set; }
    public DateTimeOffset CapturedAt { get; set; }
    public List<GenosStatus> Genoses { get; set; } = new();
    public List<CompanyStatus> Companies { get; set; } = new();
    public List<OfficeStatus> Offices { get; set; } = new();
    public List<EmployeeStatus> Employees { get; set; } = new();
    public List<JobPostingStatus> JobPostings { get; set; } = new();
    public List<JobApplicationStatus> JobApplications { get; set; } = new();
    public List<OpenPositionStatus> OpenPositions { get; set; } = new();
    public EconomyStatus Economy { get; set; } = new();
    public HousingStatus Housing { get; set; } = new();
    public LifecycleStatus Lifecycle { get; set; } = new();
    public MapSummaryStatus? Map { get; set; }
    /// <summary>
    /// The operator ledger section, populated by the engine. <b>Absent on the wire for a player</b>
    /// (GLF-72) — and absent, not empty: <c>[]</c> would claim "the ledger is empty", which is a fact we are
    /// not publishing, exactly like a <c>0</c> balance. Operator reads keep the entries.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<LedgerEntryStatus>? RecentLedger { get; set; } = new();

    /// <summary>
    /// The day-ribbon schedule read model (GDD ch.07 §7.4 item 4; ch.08 §8.5(4)) — the three lanes
    /// committed / scheduled / recorded over the current in-game day. Published on the same read the
    /// ribbon already binds for the clock, so the client keeps exactly one read and one staleness
    /// scheme: <c>schedule.asOfTick</c> IS this payload's <c>tick</c>.
    /// </summary>
    public ScheduleStatus? Schedule { get; set; }

    /// <summary>
    /// The town as a <c>Player</c> caller sees it (GLF-72): the same payload with every per-genos money
    /// field absent and the operator ledger section empty. <b>A copy, never an edit</b> — the cached
    /// payload is shared, and this view is caller-independent, so it can be built once and served to
    /// every player (the manager caches it against the source instance).
    ///
    /// <para>The ledger section is <b>omitted</b>, not emptied: a ledger entry is an amount between two
    /// entities, i.e. somebody's money, and <c>/api/economy/ledger</c> is already operator-only (#306) —
    /// <c>/api/data</c> was the same door left ajar. An <b>empty array would be a claim</b> ("the ledger is
    /// empty"), so the key is absent, the same rule as a hidden balance. Needs, names, positions and
    /// housing stay: the town is the game.</para>
    /// </summary>
    public WorldDataStatus WithoutPerGenosMoney()
    {
        var copy = (WorldDataStatus)MemberwiseClone();
        copy.Genoses = Genoses.ConvertAll(genos => genos.WithoutMoney());
        copy.RecentLedger = null;   // absent on the wire, not [] — an empty array is a claim
        return copy;
    }
}
