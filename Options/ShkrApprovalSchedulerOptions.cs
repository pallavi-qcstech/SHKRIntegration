namespace SHKRIntegration.Options;

public sealed class ShkrApprovalSchedulerOptions
{
    public const string SectionName = "ApprovalScheduler";

    public bool Enabled { get; set; }

    public int IntervalMinutes { get; set; } = 30;

    public int LockWaitSeconds { get; set; } = 120;

    public int CommandTimeoutSeconds { get; set; } = 600;

    public List<string> Procedures { get; set; } = [];
}
