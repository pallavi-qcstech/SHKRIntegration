using SHKRIntegration.Models;

namespace SHKRIntegration.Services.Scheduling;

public static class SyncStepNames
{
    public const string Vendor = "vendor";
    public const string Material = "material";
    public const string Project = "project";
    public const string Wbs = "wbs";
    public const string SalesOrder = "salesorder";
    public const string Delivery = "delivery";
    public const string Invoice = "invoice";

    public static readonly IReadOnlyList<(string Before, string After)> RequiredOrder =
    [
        (Project, Wbs),
        (SalesOrder, Delivery),
        (Delivery, Invoice)
    ];
}

public enum SyncStepOutcome
{
    Running,
    Good,
    Warning,
    Failed,
    Skipped
}

public static class SyncStepOutcomeCodes
{
    public const string Running = "Running";
    public const string Success = "Success";
    public const string Warning = "Warning";
    public const string Failed = "Failed";
    public const string Skipped = "Skipped";

    public static string ToRunStatus(this SyncStepOutcome outcome) => outcome switch
    {
        SyncStepOutcome.Running => Running,
        SyncStepOutcome.Good => Success,
        SyncStepOutcome.Warning => Warning,
        SyncStepOutcome.Failed => Failed,
        _ => Skipped
    };

    public static bool MovesWindow(this SyncStepOutcome outcome) =>
        outcome is SyncStepOutcome.Good or SyncStepOutcome.Warning;
}

public sealed record SyncStepContext(DateTime Today, DateTime WindowFrom, int VendorMaxDaysPerCall);

public sealed record SyncStepRunResult(
    bool LockBusy,
    SyncResult? Result,
    DateTime? WindowFrom,
    DateTime? WindowTo,
    string? SapError)
{
    public static SyncStepRunResult Busy() => new(true, null, null, null, null);
}

public interface ISyncStep
{
    string Name { get; }

    string ProcedureName { get; }

    Task<SyncStepRunResult> RunAsync(SyncStepContext context, CancellationToken cancellationToken);
}

public sealed record SyncRunStart(
    int? CycleRunId,
    string CycleName,
    string IntegrationName,
    string StartReason,
    DateTime? WindowFrom);

public sealed record SyncRunStarted(long RecordId, int CycleRunId);
