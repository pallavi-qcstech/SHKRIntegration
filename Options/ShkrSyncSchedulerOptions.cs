namespace SHKRIntegration.Options;

public sealed class ShkrSyncSchedulerOptions
{
    public const string SectionName = "SyncScheduler";

    public bool Enabled { get; set; }

    public bool CatchUpOnStartup { get; set; } = true;

    public TimeSpan CatchUpStartupDelay { get; set; } = TimeSpan.FromMinutes(2);

    public TimeSpan MaxStartDelay { get; set; } = TimeSpan.FromHours(2);

    public int SapDateUtcOffsetHours { get; set; } = 3;

    public int VendorMaxDaysPerCall { get; set; } = 7;

    public List<ShkrSyncCycleOptions> Cycles { get; set; } = [];

    public Dictionary<string, ShkrSyncJobOptions> Jobs { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, ShkrSyncStepOptions> Steps { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ShkrSyncCycleOptions
{
    public string Name { get; set; } = string.Empty;

    public TimeSpan TimeUtc { get; set; }

    public bool Enabled { get; set; } = true;

    public List<string> Jobs { get; set; } = [];
}

public sealed class ShkrSyncJobOptions
{
    public bool Enabled { get; set; } = true;

    public List<string> Steps { get; set; } = [];

    public bool IndependentSteps { get; set; }

    public List<string> SkipWhenFailed { get; set; } = [];
}

public sealed class ShkrSyncStepOptions
{
    public bool Enabled { get; set; } = true;

    public int OverlapDays { get; set; } = 1;

    public DateTime? InitialFromDate { get; set; }
}
