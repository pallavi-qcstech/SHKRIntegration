using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using SHKRIntegration.Options;

namespace SHKRIntegration.Services.Scheduling;

public sealed record ApprovalRunSummary(
    bool Ran,
    bool LockTaken,
    int ProcedureFailures,
    ApprovalMonitorCounts? Counts);

public sealed class ShkrApprovalSchedulerService(
    IOptions<ShkrApprovalSchedulerOptions> schedulerOptions,
    IOptions<ShkrDatabaseOptions> databaseOptions,
    ShkrApprovalMonitor monitor,
    TimeProvider timeProvider,
    ILogger<ShkrApprovalSchedulerService> logger) : BackgroundService
{
    public const string PoApprovalProcedure = "SHK_INT_APPROVE_PO_IB_PRC";
    public const string BudgetApprovalProcedure = "SHK_INT_APPROVE_BUDGET_IB_PRC";

    private readonly ShkrApprovalSchedulerOptions _options = schedulerOptions.Value;
    private readonly string _connectionString = databaseOptions.Value.ConnectionString;

    public static DateTime NextRunUtc(DateTime nowUtc, int intervalMinutes)
    {
        var hourStart = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, nowUtc.Hour, 0, 0, DateTimeKind.Utc);
        var slotsPassed = (int)((nowUtc - hourStart).Ticks / TimeSpan.FromMinutes(intervalMinutes).Ticks);
        return hourStart.AddMinutes((slotsPassed + 1) * intervalMinutes);
    }

    public static IReadOnlyList<string> Validate(ShkrApprovalSchedulerOptions options)
    {
        var errors = new List<string>();
        if (options.IntervalMinutes is < 5 or > 60 || 60 % options.IntervalMinutes != 0)
        {
            errors.Add($"ApprovalScheduler:IntervalMinutes {options.IntervalMinutes} must divide 60 and be 5-60 (5, 6, 10, 12, 15, 20, 30 or 60).");
        }

        if (options.LockWaitSeconds is < 0 or > 600)
        {
            errors.Add($"ApprovalScheduler:LockWaitSeconds {options.LockWaitSeconds} must be 0-600.");
        }

        if (options.CommandTimeoutSeconds < 30)
        {
            errors.Add($"ApprovalScheduler:CommandTimeoutSeconds {options.CommandTimeoutSeconds} is shorter than 30.");
        }

        if (options.Procedures.Count == 0 || options.Procedures.Any(p => ShkrQueueProcessorService.NormalizeProcedureName(p).Length == 0))
        {
            errors.Add("ApprovalScheduler:Procedures is empty or has an empty name.");
        }

        foreach (var name in options.Procedures)
        {
            var normalized = ShkrQueueProcessorService.NormalizeProcedureName(name);
            if (normalized.Length > 0 && !normalized.All(c => char.IsLetterOrDigit(c) || c == '_'))
            {
                errors.Add($"ApprovalScheduler: procedure name '{name}' may only contain letters, digits and _.");
            }
        }

        return errors;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            logger.LogWarning("ApprovalScheduler is OFF (ApprovalScheduler:Enabled = false) - ProcessId: {ProcessId}", Environment.ProcessId);
            return;
        }

        var errors = Validate(_options);
        if (errors.Count > 0)
        {
            logger.LogError("ApprovalScheduler NOT started, settings are invalid: {Errors}", string.Join(" | ", errors));
            return;
        }

        logger.LogInformation(
            "ApprovalScheduler started - every {Interval} minutes on the clock from the full hour (UTC), procedures: {Procedures} - ProcessId: {ProcessId}",
            _options.IntervalMinutes,
            string.Join(", ", _options.Procedures.Select(ShkrQueueProcessorService.NormalizeProcedureName)),
            Environment.ProcessId);

        try
        {
            var lastDue = DateTime.MinValue;
            while (!stoppingToken.IsCancellationRequested)
            {
                var now = timeProvider.GetUtcNow().UtcDateTime;
                var due = NextRunUtc(now > lastDue ? now : lastDue, _options.IntervalMinutes);
                lastDue = due;
                var wait = due - timeProvider.GetUtcNow().UtcDateTime;
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, timeProvider, stoppingToken);
                }

                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "ApprovalScheduler run failed: {Message}", ex.Message);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task<ApprovalRunSummary> RunOnceAsync(CancellationToken cancellationToken)
    {
        if (await monitor.CountWorkAsync(cancellationToken) == 0)
        {
            logger.LogDebug("ApprovalScheduler: nothing waiting for approval.");
            return new ApprovalRunSummary(false, false, 0, null);
        }

        await using var lockConnection = new SqlConnection(_connectionString);
        await lockConnection.OpenAsync(cancellationToken);
        if (!await ShkrSqlAppLock.TryTakeAsync(lockConnection, ShkrQueueProcessorService.LockResource, _options.LockWaitSeconds * 1000, cancellationToken))
        {
            logger.LogWarning(
                "ApprovalScheduler run skipped: the queue lock {Lock} was still held after {Seconds} s; next try at the next full hour.",
                ShkrQueueProcessorService.LockResource, _options.LockWaitSeconds);
            return new ApprovalRunSummary(true, false, 0, null);
        }

        try
        {
            var runStart = await monitor.RegisterPendingAsync(cancellationToken);
            var procedures = _options.Procedures.Select(ShkrQueueProcessorService.NormalizeProcedureName).ToList();
            var failures = 0;
            foreach (var procedure in procedures)
            {
                try
                {
                    await ExecuteProcedureAsync(procedure, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    failures++;
                    logger.LogError(ex, "ApprovalScheduler: approval procedure {Procedure} FAILED: {Message}", procedure, ex.Message);
                }
            }

            var counts = await monitor.FinalizeAsync(
                runStart,
                procedures.Contains(PoApprovalProcedure, StringComparer.OrdinalIgnoreCase),
                procedures.Contains(BudgetApprovalProcedure, StringComparer.OrdinalIgnoreCase),
                cancellationToken);

            var level = counts.Checked > 0 || counts.Approved > 0 || counts.Rejected > 0 || counts.Errors > 0 || failures > 0
                ? LogLevel.Information
                : LogLevel.Debug;
            logger.Log(
                level,
                "ApprovalScheduler run: {Checked} checked with SAP, {Approved} approved, {Rejected} rejected, {Errors} SAP call error(s), " +
                "{Waiting} still waiting ({NotChecked} not checked), {Failures} procedure failure(s). Details: {Table}.",
                counts.Checked, counts.Approved, counts.Rejected, counts.Errors, counts.StillWaiting, counts.NotChecked, failures,
                ShkrApprovalMonitor.TableName);
            return new ApprovalRunSummary(true, true, failures, counts);
        }
        finally
        {
            try
            {
                await ShkrSqlAppLock.ReleaseAsync(lockConnection, ShkrQueueProcessorService.LockResource);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "ApprovalScheduler: could not release the lock {Lock}: {Message}", ShkrQueueProcessorService.LockResource, ex.Message);
            }
        }
    }

    private async Task ExecuteProcedureAsync(string procedure, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("dbo." + procedure, connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = _options.CommandTimeoutSeconds
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
