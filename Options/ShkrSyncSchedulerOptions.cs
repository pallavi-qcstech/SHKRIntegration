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

    public Dictionary<string, ShkrSyncIntegrationOptions> Integrations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ShkrSyncCycleOptions
{
    public string Name { get; set; } = string.Empty;

    public TimeSpan TimeUtc { get; set; }

    public bool Enabled { get; set; } = true;

    public List<string> Integrations { get; set; } = [];
}

public sealed class ShkrSyncIntegrationOptions
{
    public bool Enabled { get; set; } = true;

    public int OverlapDays { get; set; } = 1;

    public DateTime? InitialFromDate { get; set; }

    public List<string> SkipWhenFailed { get; set; } = [];
}
