namespace Genelife.Api.DTOs;

public sealed class WorldDataStatus
{
    public long Tick { get; set; }
    public int Year { get; set; }
    public int Month { get; set; }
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
    public List<LedgerEntryStatus> RecentLedger { get; set; } = new();

    /// <summary>
    /// The day-ribbon schedule read model (GDD ch.07 §7.4 item 4; ch.08 §8.5(4)) — the three lanes
    /// committed / scheduled / recorded over the current in-game day. Published on the same read the
    /// ribbon already binds for the clock, so the client keeps exactly one read and one staleness
    /// scheme: <c>schedule.asOfTick</c> IS this payload's <c>tick</c>.
    /// </summary>
    public ScheduleStatus? Schedule { get; set; }
}
