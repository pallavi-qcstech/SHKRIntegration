using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using SHKRIntegration.Models;
using SHKRIntegration.Options;

namespace SHKRIntegration.Services.Scheduling;

public sealed record SapApprovalRunSummary(
    bool Ran,
    bool LockTaken,
    int ProcedureFailures,
    ApprovalMonitorCounts? Counts);

public sealed class ShkrSapApprovalSchedulerService(
    IOptions<ShkrSapApprovalSchedulerOptions> schedulerOptions,
    IOptions<ShkrDatabaseOptions> databaseOptions,
    ShkrApprovalMonitor monitor,
    TimeProvider timeProvider,
    ILogger<ShkrSapApprovalSchedulerService> logger)
    : ShkrClockScheduler(schedulerOptions.Value, timeProvider, logger)
{
    private readonly ShkrSapApprovalSchedulerOptions _options = schedulerOptions.Value;
    private readonly string _connectionString = databaseOptions.Value.ConnectionString;

    protected override string Name => "SapApprovalScheduler";

    protected override string SectionName => ShkrSapApprovalSchedulerOptions.SectionName;

    protected override string Describe() =>
        $"procedures: {string.Join(", ", _options.Procedures.Select(ShkrSql.NormalizeProcedureName))}";

    protected override IReadOnlyList<string> CheckSettings() => Validate(_options);

    protected override Task RunScheduledAsync(CancellationToken cancellationToken) => RunOnceAsync(cancellationToken);

    public static IReadOnlyList<string> Validate(ShkrSapApprovalSchedulerOptions options)
    {
        var errors = ValidateClock(options, ShkrSapApprovalSchedulerOptions.SectionName);
        ValidateProcedures(errors, $"{ShkrSapApprovalSchedulerOptions.SectionName}:Procedures", options.Procedures);
        return errors;
    }

    public async Task<SapApprovalRunSummary> RunOnceAsync(CancellationToken cancellationToken)
    {
        if (await monitor.CountWorkAsync(cancellationToken) == 0)
        {
            Logger.LogDebug("SapApprovalScheduler: nothing waiting for approval.");
            return new SapApprovalRunSummary(false, false, 0, null);
        }

        await using var sqlLock = await ShkrSql.TakeLockAsync(_connectionString, ShkrSql.SchedulerLock, _options.LockWaitSeconds, Logger, cancellationToken);
        if (sqlLock is null)
        {
            Logger.LogWarning(
                "SapApprovalScheduler run skipped: the lock {Lock} was still held after {Seconds} s (a SAP Integration Scheduler run or another process); next try at the next slot.",
                ShkrSql.SchedulerLock, _options.LockWaitSeconds);
            return new SapApprovalRunSummary(true, false, 0, null);
        }

        await monitor.RegisterPendingAsync(cancellationToken);
        var procedures = _options.Procedures.Select(ShkrSql.NormalizeProcedureName).ToList();
        var failures = 0;
        foreach (var procedure in procedures)
        {
            try
            {
                await ShkrSql.ExecuteProcedureAsync(_connectionString, procedure, _options.CommandTimeoutSeconds, null, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                failures++;
                Logger.LogError(ex, "SapApprovalScheduler: approval procedure {Procedure} FAILED: {Message}", procedure, ex.Message);
            }
        }

        var counts = await monitor.FinalizeAsync(cancellationToken);

        var level = counts.Approved > 0 || counts.Rejected > 0 || counts.Errors > 0 || failures > 0
            ? LogLevel.Information
            : LogLevel.Debug;
        Logger.Log(
            level,
            "SapApprovalScheduler run: {Approved} approved, {Rejected} rejected, {Waiting} still waiting ({Errors} with a SAP call error), " +
            "{Failures} procedure failure(s). Details: {Table}.",
            counts.Approved, counts.Rejected, counts.StillWaiting, counts.Errors, failures, ShkrApprovalMonitor.TableName);
        return new SapApprovalRunSummary(true, true, failures, counts);
    }
}

public sealed record ApprovalMonitorCounts(int Approved, int Rejected, int StillWaiting, int Errors);

public sealed class ShkrApprovalMonitor(IOptions<ShkrDatabaseOptions> databaseOptions, ILogger<ShkrApprovalMonitor> logger)
{
    public const string TableName = "dbo.xx_int_approval_schdlr_tbl";
    public const string NoStatus = "NoStatus";
    public const string Error = "Error";
    public const int MaxSapStatusLength = 200;
    public const int MaxErrorLength = 2000;

    private const string ApprovalTranTypes = "'Commitments', 'CommitmentCOs', 'BudgetRequests', 'Budgets'";
    private const string Open = "'Pending', 'Error'";

    private readonly string _connectionString = databaseOptions.Value.ConnectionString;

    public static (string Result, string? SapStatus, string? Error) Classify(StatusReadResult read)
    {
        if (read.Error is not null)
        {
            var error = read.SapHttpStatus is { } http ? $"SAP HTTP {http}: {read.Error}" : read.Error;
            return (Error, Truncate(read.SapStatus, MaxSapStatusLength), Truncate(error, MaxErrorLength));
        }

        if (read.SapHttpStatus is not (>= 200 and < 300))
        {
            return (Error, Truncate(read.SapStatus, MaxSapStatusLength),
                Truncate($"SAP HTTP {read.SapHttpStatus}: {read.SapMessage}", MaxErrorLength));
        }

        return (read.ApprovalStatus ?? NoStatus, Truncate(read.SapStatus, MaxSapStatusLength), null);
    }

    public static string SapMessage((string Result, string? SapStatus, string? Error) check) =>
        check.Error ?? (check.SapStatus is null ? "SAP gave no status" : $"SAP status: {check.SapStatus}");

    public async Task<int> CountWorkAsync(CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT (SELECT COUNT(*) FROM dbo.xx_integration_tbl WHERE status = 'P' AND tran_type IN ({ApprovalTranTypes}))
                 + (SELECT COUNT(*) FROM {TableName} WHERE status IN ({Open}))
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async Task RegisterPendingAsync(CancellationToken cancellationToken)
    {
        var sql = $"""
            INSERT INTO {TableName} (queue_record_id, tran_type, sap_number, status)
            SELECT q.record_id, q.tran_type,
                   CASE WHEN q.tran_type IN ('BudgetRequests', 'Budgets')
                        THEN (SELECT TOP 1 b.project_code FROM dbo.xx_budget_hdr_stg_tbl_ob b
                              WHERE b.pmweb_budget_id = q.tran_id AND b.attribute1 = q.tran_type AND b.process_status = 'S'
                              ORDER BY b.record_id DESC)
                        ELSE NULLIF(q.erp_txn_number, '') END,
                   'Pending'
            FROM dbo.xx_integration_tbl q
            WHERE q.status = 'P'
              AND q.tran_type IN ({ApprovalTranTypes})
              AND NOT EXISTS (SELECT 1 FROM {TableName} m WHERE m.queue_record_id = q.record_id);
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ApprovalMonitorCounts> FinalizeAsync(CancellationToken cancellationToken)
    {
        var sql = $"""
            DECLARE @Done TABLE (status varchar(20));

            UPDATE m
            SET status = CASE WHEN q.record_id IS NULL THEN 'Closed' WHEN q.status = 'S' THEN 'Approved' ELSE 'Rejected' END,
                sap_number = COALESCE(m.sap_number, NULLIF(q.erp_txn_number, '')),
                sap_message = CASE WHEN q.record_id IS NULL THEN N'queue row no longer exists' ELSE LEFT(q.error_msg, 2000) END,
                last_update_date = SYSUTCDATETIME()
            OUTPUT inserted.status INTO @Done
            FROM {TableName} m
            LEFT JOIN dbo.xx_integration_tbl q ON q.record_id = m.queue_record_id
            WHERE m.status IN ({Open})
              AND (q.record_id IS NULL OR q.status IN ('S', 'E'));

            SELECT
                (SELECT COUNT(*) FROM @Done WHERE status = 'Approved'),
                (SELECT COUNT(*) FROM @Done WHERE status = 'Rejected'),
                (SELECT COUNT(*) FROM {TableName} WHERE status IN ({Open})),
                (SELECT COUNT(*) FROM {TableName} WHERE status = 'Error');
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        int Read(int i) => reader.IsDBNull(i) ? 0 : Convert.ToInt32(reader.GetValue(i));
        return new ApprovalMonitorCounts(Read(0), Read(1), Read(2), Read(3));
    }

    public async Task RecordCheckAsync(StatusReadResult read, CancellationToken cancellationToken)
    {
        if (read.RecordId <= 0 || read.RecordId > int.MaxValue || read.ReplyStatusCode == StatusCodes.Status404NotFound)
        {
            return;
        }

        var check = Classify(read);
        var sql = $"""
            UPDATE {TableName}
            SET status = @Status,
                sap_message = @SapMessage,
                sap_number = COALESCE(@SapNumber, sap_number),
                last_update_date = SYSUTCDATETIME()
            WHERE queue_record_id = @RecordId AND status IN ({Open});

            IF @@ROWCOUNT = 0 AND NOT EXISTS (SELECT 1 FROM {TableName} WHERE queue_record_id = @RecordId)
                INSERT INTO {TableName} (queue_record_id, tran_type, sap_number, status, sap_message)
                SELECT q.record_id, q.tran_type, COALESCE(@SapNumber, NULLIF(q.erp_txn_number, '')), @Status, @SapMessage
                FROM dbo.xx_integration_tbl q
                WHERE q.record_id = @RecordId AND q.tran_type IN ({ApprovalTranTypes});
            """;
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.Add("@RecordId", SqlDbType.BigInt).Value = read.RecordId;
            command.Parameters.Add("@Status", SqlDbType.VarChar, 20).Value = check.Result == Error ? Error : "Pending";
            command.Parameters.Add("@SapMessage", SqlDbType.NVarChar, MaxErrorLength).Value = SapMessage(check);
            command.Parameters.Add("@SapNumber", SqlDbType.VarChar, 150).Value = (object?)read.SapNumber ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Approval monitor: could not record the status check of queue row {RecordId}: {Message}", read.RecordId, ex.Message);
        }
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static string? Truncate(string? value, int maxLength) =>
        value is null || value.Length <= maxLength ? value : value[..maxLength];
}
