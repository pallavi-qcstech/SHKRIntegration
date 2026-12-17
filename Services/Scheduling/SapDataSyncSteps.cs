using SHKRIntegration.Models;
using SHKRIntegration.Services.SapDataSync;

namespace SHKRIntegration.Services.Scheduling;

public static class SapDataSyncStepNames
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

public enum SapDataSyncStepOutcome
{
    Running,
    Good,
    Warning,
    Failed,
    Skipped
}

public static class SapDataSyncStepOutcomeCodes
{
    public const string Running = "Running";
    public const string Success = "Success";
    public const string Warning = "Warning";
    public const string Failed = "Failed";
    public const string Skipped = "Skipped";

    public static string ToRunStatus(this SapDataSyncStepOutcome outcome) => outcome switch
    {
        SapDataSyncStepOutcome.Running => Running,
        SapDataSyncStepOutcome.Good => Success,
        SapDataSyncStepOutcome.Warning => Warning,
        SapDataSyncStepOutcome.Failed => Failed,
        _ => Skipped
    };

    public static bool MovesWindow(this SapDataSyncStepOutcome outcome) =>
        outcome is SapDataSyncStepOutcome.Good or SapDataSyncStepOutcome.Warning;
}

public sealed record SapDataSyncStepContext(DateTime Today, DateTime WindowFrom, int VendorMaxDaysPerCall);

public sealed record SapDataSyncStepRunResult(
    bool LockBusy,
    SyncResult? Result,
    DateTime? WindowFrom,
    DateTime? WindowTo,
    string? SapError)
{
    public static SapDataSyncStepRunResult Busy() => new(true, null, null, null, null);
}

public interface ISapDataSyncStep
{
    string Name { get; }

    string ProcedureName { get; }

    Task<SapDataSyncStepRunResult> RunAsync(SapDataSyncStepContext context, CancellationToken cancellationToken);
}

public sealed record SapDataSyncRunStart(
    int? CycleRunId,
    string CycleName,
    string IntegrationName,
    string StartReason,
    DateTime? WindowFrom);

public sealed record SapDataSyncRunStarted(long RecordId, int CycleRunId);

public sealed record SapDataSyncDateWindowStepDefinition(
    string Name,
    string ProcedureName,
    Func<IServiceProvider, DateTime, DateTime, CancellationToken, Task<SyncResult>> Run);

public sealed class SapDataSyncDateWindowStep(SapDataSyncDateWindowStepDefinition definition, IServiceScopeFactory scopeFactory) : ISapDataSyncStep
{
    public const string SapDateFormat = "yyyyMMdd";

    public static readonly IReadOnlyList<SapDataSyncDateWindowStepDefinition> Definitions =
    [
        new(SapDataSyncStepNames.Material, ShkrMaterialService.ProcedureName,
            (sp, from, today, ct) => sp.GetRequiredService<ShkrMaterialService>()
                .FetchSapDataToStagingTableAsync(null, from.ToString(SapDateFormat), today.ToString(SapDateFormat), ct)),
        new(SapDataSyncStepNames.Project, ShkrProjectService.ProcedureName,
            (sp, from, _, ct) => sp.GetRequiredService<ShkrProjectService>().FetchSapDataToStagingTableAsync(from, ct)),
        new(SapDataSyncStepNames.Wbs, ShkrWBSService.ProcedureName,
            (sp, from, _, ct) => sp.GetRequiredService<ShkrWBSService>().FetchSapDataToStagingTableAsync(from, ct)),
        new(SapDataSyncStepNames.SalesOrder, ShkrSalesOrderService.ProcedureName,
            (sp, from, _, ct) => sp.GetRequiredService<ShkrSalesOrderService>().FetchSapDataToStagingTableAsync(from, ct)),
        new(SapDataSyncStepNames.Delivery, ShkrDeliveryService.ProcedureName,
            (sp, from, _, ct) => sp.GetRequiredService<ShkrDeliveryService>().FetchSapDataToStagingTableAsync(from, ct)),
        new(SapDataSyncStepNames.Invoice, ShkrInvoiceService.ProcedureName,
            (sp, from, _, ct) => sp.GetRequiredService<ShkrInvoiceService>().FetchSapDataToStagingTableAsync(from, ct))
    ];

    public string Name => definition.Name;

    public string ProcedureName => definition.ProcedureName;

    public async Task<SapDataSyncStepRunResult> RunAsync(SapDataSyncStepContext context, CancellationToken cancellationToken)
    {
        var from = context.WindowFrom;

        using var runLock = ShkrSapDataSyncRunLock.TryAcquire(Name);
        if (runLock is null)
        {
            return SapDataSyncStepRunResult.Busy();
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var result = await definition.Run(scope.ServiceProvider, from, context.Today, cancellationToken);
        return new SapDataSyncStepRunResult(false, result, from, context.Today, null);
    }
}

public sealed class SapDataSyncVendorStep(ShkrVendorService vendorService) : ISapDataSyncStep
{
    public string Name => SapDataSyncStepNames.Vendor;

    public string ProcedureName => ShkrVendorService.ProcedureName;

    public async Task<SapDataSyncStepRunResult> RunAsync(SapDataSyncStepContext context, CancellationToken cancellationToken)
    {
        var run = await vendorService.RunForSchedulerAsync(
            context.WindowFrom, context.Today, context.VendorMaxDaysPerCall, cancellationToken);
        if (run is null)
        {
            return SapDataSyncStepRunResult.Busy();
        }

        var windowTo = run.SapError is null ? run.WindowEnd : run.WindowReachedTo;
        return new SapDataSyncStepRunResult(false, run.Result, run.WindowStart, windowTo, run.SapError);
    }
}

public static class SapDataSyncStepClassifier
{
    public static (SapDataSyncStepOutcome Outcome, string Message) Classify(ISapDataSyncStep step, SapDataSyncStepRunResult run)
    {
        if (run.LockBusy)
        {
            return (SapDataSyncStepOutcome.Skipped, $"a manual {step.Name} run is in progress (lock held)");
        }

        if (run.Result is null)
        {
            return (SapDataSyncStepOutcome.Failed, run.SapError ?? "no result");
        }

        var result = run.Result;
        var sp = result.StoredProcedure;
        var eRows = CountErrorRows(sp?.StagingRowsOfThisCall);
        var counts = $"fetched {result.Fetched}, staged {result.Staged}, failed {result.Failed}, E rows {eRows}"
            + (result.SkippedSameVersion is > 0 ? $", same version skipped {result.SkippedSameVersion}" : string.Empty);

        if (sp is null || !sp.Completed || sp.Error is not null)
        {
            return (SapDataSyncStepOutcome.Failed, $"{step.ProcedureName} failed: {sp?.Error ?? "not run"} ({counts})");
        }

        if (run.SapError is not null)
        {
            return (SapDataSyncStepOutcome.Failed, $"SAP call failed: {run.SapError} ({counts})");
        }

        var duplicateKeys = WbsDuplicateKeyErrors(step, run);
        if (duplicateKeys.Count > 0)
        {
            return (SapDataSyncStepOutcome.Failed,
                $"{step.ProcedureName} wrote {duplicateKeys.Count} duplicate key error(s) to xx_int_ErrorLog; its WBS section did not run ({counts})");
        }

        if (result.Failed > 0 && step.Name != SapDataSyncStepNames.Vendor)
        {
            return (SapDataSyncStepOutcome.Failed, $"{result.Failed} record(s) could not be staged ({counts})");
        }

        if (result.Failed > 0 || eRows > 0 || sp.ErrorLog.Count > 0 || sp.CheckError is not null)
        {
            var extra = sp.ErrorLog.Count > 0 ? $"; {sp.ErrorLog.Count} xx_int_ErrorLog row(s)" : string.Empty;
            extra += sp.CheckError is not null ? $"; {sp.CheckError}" : string.Empty;
            return (SapDataSyncStepOutcome.Warning, counts + extra);
        }

        return (SapDataSyncStepOutcome.Good, counts);
    }

    public static IReadOnlyList<SapDataSyncErrorLogEntry> WbsDuplicateKeyErrors(ISapDataSyncStep step, SapDataSyncStepRunResult run) =>
        step.Name == SapDataSyncStepNames.Wbs && run.Result?.StoredProcedure is { } sp
            ? sp.ErrorLog
                .Where(e => e.ErrorNumber is 2601 or 2627
                    && (e.ErrorProcedure is null || e.ErrorProcedure.Contains("SAPCOSTCODE", StringComparison.OrdinalIgnoreCase)))
                .ToList()
            : [];

    public static int CountErrorRows(IReadOnlyDictionary<string, int>? statusCounts) =>
        statusCounts is null
            ? 0
            : statusCounts.Where(kv => kv.Key.Contains('E', StringComparison.Ordinal)).Sum(kv => kv.Value);
}
