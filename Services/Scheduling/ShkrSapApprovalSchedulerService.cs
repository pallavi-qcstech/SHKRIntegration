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
    public const string PoApprovalProcedure = "SHK_INT_APPROVE_PO_IB_PRC";
    public const string BudgetApprovalProcedure = "SHK_INT_APPROVE_BUDGET_IB_PRC";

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

        var runStart = await monitor.RegisterPendingAsync(cancellationToken);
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

        var counts = await monitor.FinalizeAsync(
            runStart,
            procedures.Contains(PoApprovalProcedure, StringComparer.OrdinalIgnoreCase),
            procedures.Contains(BudgetApprovalProcedure, StringComparer.OrdinalIgnoreCase),
            cancellationToken);

        var level = counts.Checked > 0 || counts.Approved > 0 || counts.Rejected > 0 || counts.Errors > 0 || failures > 0
            ? LogLevel.Information
            : LogLevel.Debug;
        Logger.Log(
            level,
            "SapApprovalScheduler run: {Checked} checked with SAP, {Approved} approved, {Rejected} rejected, {Errors} SAP call error(s), " +
            "{Waiting} still waiting ({NotChecked} not checked), {Failures} procedure failure(s). Details: {Table}.",
            counts.Checked, counts.Approved, counts.Rejected, counts.Errors, counts.StillWaiting, counts.NotChecked, failures,
            ShkrApprovalMonitor.TableName);
        return new SapApprovalRunSummary(true, true, failures, counts);
    }
}

public sealed record ApprovalMonitorCounts(int Checked, int Approved, int Rejected, int StillWaiting, int Errors, int NotChecked);

public sealed class ShkrApprovalMonitor(IOptions<ShkrDatabaseOptions> databaseOptions, ILogger<ShkrApprovalMonitor> logger)
{
    public const string TableName = "dbo.xx_int_approval_schdlr_tbl";
    public const string NoStatus = "NoStatus";
    public const string Error = "Error";
    public const int MaxSapStatusLength = 200;
    public const int MaxErrorLength = 2000;

    private const string ApprovalTranTypes = "'Commitments', 'CommitmentCOs', 'BudgetRequests', 'Budgets'";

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

    public async Task<int> CountWorkAsync(CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT (SELECT COUNT(*) FROM dbo.xx_integration_tbl WHERE status = 'P' AND tran_type IN ({ApprovalTranTypes}))
                 + (SELECT COUNT(*) FROM {TableName} WHERE final_result IS NULL)
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async Task<DateTime> RegisterPendingAsync(CancellationToken cancellationToken)
    {
        var sql = $"""
            DECLARE @RunStart datetime2(0) = DATEADD(SECOND, -1, CAST(SYSUTCDATETIME() AS datetime2(0)));

            INSERT INTO {TableName}
                (queue_record_id, tran_type, tran_id, wf_document_id, sap_number, first_seen_pending_utc, queue_status, creation_date, last_update_date)
            SELECT q.record_id, q.tran_type, q.tran_id, q.wf_document_id,
                   CASE WHEN q.tran_type IN ('BudgetRequests', 'Budgets')
                        THEN (SELECT TOP 1 b.project_code FROM dbo.xx_budget_hdr_stg_tbl_ob b
                              WHERE b.pmweb_budget_id = q.tran_id AND b.attribute1 = q.tran_type AND b.process_status = 'S'
                              ORDER BY b.record_id DESC)
                        ELSE NULLIF(q.erp_txn_number, '') END,
                   SYSUTCDATETIME(), q.status, SYSUTCDATETIME(), SYSUTCDATETIME()
            FROM dbo.xx_integration_tbl q
            WHERE q.status = 'P'
              AND q.tran_type IN ({ApprovalTranTypes})
              AND NOT EXISTS (SELECT 1 FROM {TableName} m WHERE m.queue_record_id = q.record_id);

            SELECT @RunStart;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        return (DateTime)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<ApprovalMonitorCounts> FinalizeAsync(
        DateTime runStartUtc, bool poApprovalOn, bool budgetApprovalOn, CancellationToken cancellationToken)
    {
        var sql = $"""
            UPDATE m
            SET queue_status = q.status,
                sap_number = COALESCE(m.sap_number, NULLIF(q.erp_txn_number, '')),
                final_result = CASE WHEN q.record_id IS NULL THEN 'QueueRowGone'
                                    WHEN q.status = 'S' THEN 'Approved'
                                    WHEN q.status = 'E' THEN 'Rejected' END,
                completed_utc = CASE WHEN q.record_id IS NULL OR q.status IN ('S', 'E') THEN SYSUTCDATETIME() END,
                note = n.note,
                last_check_result = CASE WHEN m.last_check_result IS NULL AND n.note LIKE 'not checked%' THEN 'NotChecked'
                                         ELSE m.last_check_result END,
                last_update_date = SYSUTCDATETIME()
            FROM {TableName} m
            LEFT JOIN dbo.xx_integration_tbl q ON q.record_id = m.queue_record_id
            LEFT JOIN dbo.Workflow_Documents wd ON wd.Id = q.wf_document_id
            CROSS APPLY (SELECT note = CASE
                WHEN q.record_id IS NULL THEN 'queue row no longer exists'
                WHEN q.status IN ('S', 'E') THEN LEFT(q.error_msg, 500)
                WHEN q.status <> 'P' THEN 'queue row is ' + q.status + ', no longer waiting for approval'
                WHEN q.error_msg LIKE '%did not record the Reject%'
                    THEN 'SAP rejected, but PMWeb did not record the Reject (Reject not allowed on this step for user 5?) - still P'
                WHEN wd.Id IS NULL OR wd.CurrentPendingStepId IS NULL OR wd.CurrentPendingStepId <> q.wf_curr_step_id
                    THEN 'not checked - workflow no longer at the integration step'
                WHEN m.tran_type = 'Budgets' THEN 'not checked - the budget approval procedure does not read Budgets'
                WHEN m.tran_type = 'BudgetRequests' AND @BudgetApprovalOn = 0 THEN 'not checked - budget approval off'
                WHEN m.tran_type IN ('Commitments', 'CommitmentCOs') AND @PoApprovalOn = 0 THEN 'not checked - PO approval off'
                WHEN m.tran_type IN ('Commitments', 'CommitmentCOs') AND (q.erp_txn_number IS NULL OR q.erp_txn_number = '')
                    THEN 'not checked - no SAP PO number on the queue row'
                WHEN m.tran_type IN ('Commitments', 'CommitmentCOs') AND (m.last_check_utc IS NULL OR m.last_check_utc < @RunStart)
                    THEN 'not checked in the last run'
                END) n
            WHERE m.final_result IS NULL;

            SELECT
                SUM(CASE WHEN last_check_utc >= @RunStart THEN 1 ELSE 0 END),
                SUM(CASE WHEN final_result = 'Approved' AND completed_utc >= @RunStart THEN 1 ELSE 0 END),
                SUM(CASE WHEN final_result = 'Rejected' AND completed_utc >= @RunStart THEN 1 ELSE 0 END),
                SUM(CASE WHEN final_result IS NULL THEN 1 ELSE 0 END),
                SUM(CASE WHEN final_result IS NULL AND last_check_result = 'Error' AND last_check_utc >= @RunStart THEN 1 ELSE 0 END),
                SUM(CASE WHEN final_result IS NULL AND note LIKE 'not checked%' THEN 1 ELSE 0 END)
            FROM {TableName}
            WHERE final_result IS NULL OR completed_utc >= @RunStart OR last_check_utc >= @RunStart;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@RunStart", SqlDbType.DateTime2).Value = runStartUtc;
        command.Parameters.Add("@PoApprovalOn", SqlDbType.Bit).Value = poApprovalOn;
        command.Parameters.Add("@BudgetApprovalOn", SqlDbType.Bit).Value = budgetApprovalOn;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        int Read(int i) => reader.IsDBNull(i) ? 0 : Convert.ToInt32(reader.GetValue(i));
        return new ApprovalMonitorCounts(Read(0), Read(1), Read(2), Read(3), Read(4), Read(5));
    }

    public async Task RecordCheckAsync(StatusReadResult read, CancellationToken cancellationToken)
    {
        if (read.RecordId <= 0 || read.RecordId > int.MaxValue || read.ReplyStatusCode == StatusCodes.Status404NotFound)
        {
            return;
        }

        var (result, sapStatus, error) = Classify(read);
        var sql = $"""
            UPDATE {TableName}
            SET check_count = check_count + 1,
                first_check_utc = COALESCE(first_check_utc, SYSUTCDATETIME()),
                last_check_utc = SYSUTCDATETIME(),
                last_check_result = @Result,
                last_sap_status = @SapStatus,
                last_error = @Error,
                sap_number = COALESCE(@SapNumber, sap_number),
                note = CASE WHEN note LIKE 'not checked%' THEN NULL ELSE note END,
                last_update_date = SYSUTCDATETIME()
            WHERE queue_record_id = @RecordId;

            IF @@ROWCOUNT = 0
                INSERT INTO {TableName}
                    (queue_record_id, tran_type, tran_id, wf_document_id, sap_number, first_seen_pending_utc, first_check_utc, last_check_utc,
                     check_count, last_check_result, last_sap_status, last_error, queue_status, creation_date, last_update_date)
                SELECT q.record_id, q.tran_type, q.tran_id, q.wf_document_id, COALESCE(@SapNumber, NULLIF(q.erp_txn_number, '')),
                       SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), 1, @Result, @SapStatus, @Error, q.status,
                       SYSUTCDATETIME(), SYSUTCDATETIME()
                FROM dbo.xx_integration_tbl q
                WHERE q.record_id = @RecordId AND q.tran_type IN ({ApprovalTranTypes});
            """;
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.Add("@RecordId", SqlDbType.BigInt).Value = read.RecordId;
            command.Parameters.Add("@Result", SqlDbType.VarChar, 20).Value = result;
            command.Parameters.Add("@SapStatus", SqlDbType.NVarChar, MaxSapStatusLength).Value = (object?)sapStatus ?? DBNull.Value;
            command.Parameters.Add("@Error", SqlDbType.NVarChar, MaxErrorLength).Value = (object?)error ?? DBNull.Value;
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
