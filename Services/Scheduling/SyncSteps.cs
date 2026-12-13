using SHKRIntegration.Models;

namespace SHKRIntegration.Services.Scheduling;

public sealed record DateWindowSyncStepDefinition(
    string Name,
    string ProcedureName,
    Func<IServiceProvider, DateTime, DateTime, CancellationToken, Task<SyncResult>> Run);

public sealed class DateWindowSyncStep(DateWindowSyncStepDefinition definition, IServiceScopeFactory scopeFactory) : ISyncStep
{
    public const string SapDateFormat = "yyyyMMdd";

    public static readonly IReadOnlyList<DateWindowSyncStepDefinition> Definitions =
    [
        new(SyncStepNames.Material, ShkrMaterialService.ProcedureName,
            (sp, from, today, ct) => sp.GetRequiredService<ShkrMaterialService>()
                .FetchSapDataToStagingTableAsync(null, from.ToString(SapDateFormat), today.ToString(SapDateFormat), ct)),
        new(SyncStepNames.Project, ShkrProjectService.ProcedureName,
            (sp, from, _, ct) => sp.GetRequiredService<ShkrProjectService>().FetchSapDataToStagingTableAsync(from, ct)),
        new(SyncStepNames.Wbs, ShkrWBSService.ProcedureName,
            (sp, from, _, ct) => sp.GetRequiredService<ShkrWBSService>().FetchSapDataToStagingTableAsync(from, ct)),
        new(SyncStepNames.SalesOrder, ShkrSalesOrderService.ProcedureName,
            (sp, from, _, ct) => sp.GetRequiredService<ShkrSalesOrderService>().FetchSapDataToStagingTableAsync(from, ct)),
        new(SyncStepNames.Delivery, ShkrDeliveryService.ProcedureName,
            (sp, from, _, ct) => sp.GetRequiredService<ShkrDeliveryService>().FetchSapDataToStagingTableAsync(from, ct)),
        new(SyncStepNames.Invoice, ShkrInvoiceService.ProcedureName,
            (sp, from, _, ct) => sp.GetRequiredService<ShkrInvoiceService>().FetchSapDataToStagingTableAsync(from, ct))
    ];

    public string Name => definition.Name;

    public string ProcedureName => definition.ProcedureName;

    public async Task<SyncStepRunResult> RunAsync(SyncStepContext context, CancellationToken cancellationToken)
    {
        var from = context.WindowFrom;

        using var runLock = ShkrSyncRunLock.TryAcquire(Name);
        if (runLock is null)
        {
            return SyncStepRunResult.Busy();
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var result = await definition.Run(scope.ServiceProvider, from, context.Today, cancellationToken);
        return new SyncStepRunResult(false, result, from, context.Today, null);
    }
}

public sealed class VendorSyncStep(ShkrVendorService vendorService) : ISyncStep
{
    public string Name => SyncStepNames.Vendor;

    public string ProcedureName => ShkrVendorService.ProcedureName;

    public async Task<SyncStepRunResult> RunAsync(SyncStepContext context, CancellationToken cancellationToken)
    {
        var run = await vendorService.RunForSchedulerAsync(
            context.WindowFrom, context.Today, context.VendorMaxDaysPerCall, cancellationToken);
        if (run is null)
        {
            return SyncStepRunResult.Busy();
        }

        var windowTo = run.SapError is null ? run.WindowEnd : run.WindowReachedTo;
        return new SyncStepRunResult(false, run.Result, run.WindowStart, windowTo, run.SapError);
    }
}
