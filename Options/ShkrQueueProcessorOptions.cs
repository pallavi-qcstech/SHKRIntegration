namespace SHKRIntegration.Options;

public sealed class ShkrQueueProcessorOptions
{
    public const string SectionName = "QueueProcessor";

    public bool Enabled { get; set; }

    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan StartupDelay { get; set; } = TimeSpan.FromMinutes(1);

    public int CommandTimeoutSeconds { get; set; } = 600;

    public string StartProcedure { get; set; } = "SHK_INT_START_INTEGRATION";

    public List<string> AllowedProcedures { get; set; } = [];

    public List<string> ApprovalProcedures { get; set; } = [];
}
