using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using SHKRIntegration.Options;

namespace SHKRIntegration.Services.Scheduling;

public sealed record SapIntegrationQueueRow(long RecordId, long? DocumentId, long TranId, string? TranType, string? ProcedureName);

public sealed record SapIntegrationRunSummary(
    bool LockTaken,
    int Queued,
    int Processed,
    int Failed,
    int NotAllowed,
    int BlockedByStuckRow,
    IReadOnlyDictionary<string, int> ResultStatuses);

public sealed class ShkrSapIntegrationSchedulerService(
    IOptions<ShkrSapIntegrationSchedulerOptions> schedulerOptions,
    IOptions<ShkrDatabaseOptions> databaseOptions,
    TimeProvider timeProvider,
    ILogger<ShkrSapIntegrationSchedulerService> logger)
    : ShkrClockScheduler(schedulerOptions.Value, timeProvider, logger)
{
    public const int MaxErrorLength = 4000;

    private readonly ShkrSapIntegrationSchedulerOptions _options = schedulerOptions.Value;
    private readonly string _connectionString = databaseOptions.Value.ConnectionString;

    protected override string Name => "SapIntegrationScheduler";

    protected override string SectionName => ShkrSapIntegrationSchedulerOptions.SectionName;

    protected override string Describe() =>
        $"start procedure {ShkrSql.NormalizeProcedureName(_options.StartProcedure)}, allowed: {string.Join(", ", _options.AllowedProcedures.Select(ShkrSql.NormalizeProcedureName))}";

    protected override IReadOnlyList<string> CheckSettings() => Validate(_options);

    protected override Task RunScheduledAsync(CancellationToken cancellationToken) => RunOnceAsync(cancellationToken);

    public static IReadOnlyList<string> Validate(ShkrSapIntegrationSchedulerOptions options)
    {
        var errors = ValidateClock(options, ShkrSapIntegrationSchedulerOptions.SectionName);
        ValidateProcedures(errors, $"{ShkrSapIntegrationSchedulerOptions.SectionName}:StartProcedure", [options.StartProcedure]);
        ValidateProcedures(errors, $"{ShkrSapIntegrationSchedulerOptions.SectionName}:AllowedProcedures", options.AllowedProcedures);
        return errors;
    }

    public async Task<SapIntegrationRunSummary> RunOnceAsync(CancellationToken cancellationToken)
    {
        await using var sqlLock = await ShkrSql.TakeLockAsync(_connectionString, ShkrSql.SchedulerLock, _options.LockWaitSeconds, Logger, cancellationToken);
        if (sqlLock is null)
        {
            Logger.LogWarning(
                "SapIntegrationScheduler run skipped: the lock {Lock} was still held after {Seconds} s (a SAP Approval Scheduler run or another process); next try at the next slot.",
                ShkrSql.SchedulerLock, _options.LockWaitSeconds);
            return new SapIntegrationRunSummary(false, 0, 0, 0, 0, 0, new Dictionary<string, int>());
        }

        await ShkrSql.ExecuteProcedureAsync(
            _connectionString, ShkrSql.NormalizeProcedureName(_options.StartProcedure), _options.CommandTimeoutSeconds, null, cancellationToken);

        var allowed = _options.AllowedProcedures
            .Select(ShkrSql.NormalizeProcedureName)
            .ToDictionary(p => p, p => p, StringComparer.OrdinalIgnoreCase);

        var rows = await ReadQueuedRowsAsync(cancellationToken);
        var stuckDocuments = await ReadStuckDocumentsAsync(cancellationToken);

        int processed = 0, failed = 0, notAllowed = 0, blocked = 0;
        var statuses = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!allowed.TryGetValue(ShkrSql.NormalizeProcedureName(row.ProcedureName), out var procedure))
            {
                notAllowed++;
                Logger.LogWarning(
                    "SapIntegrationScheduler: queue row {RecordId} ({TranType} {TranId}) names procedure '{Procedure}', which is not in SapIntegrationScheduler:AllowedProcedures - left at N.",
                    row.RecordId, row.TranType, row.TranId, row.ProcedureName);
                continue;
            }

            if (row.DocumentId is { } documentId && stuckDocuments.Contains(documentId))
            {
                blocked++;
                Logger.LogWarning(
                    "SapIntegrationScheduler: queue row {RecordId} ({TranType} {TranId}) NOT run: document {DocumentId} has a row left at I by an earlier failed run. " +
                    "Check it in SAP and PMWeb first; set that I row to E to let it be queued again.",
                    row.RecordId, row.TranType, row.TranId, documentId);
                continue;
            }

            if (!await ClaimAsync(row.RecordId, cancellationToken))
            {
                Logger.LogInformation("SapIntegrationScheduler: queue row {RecordId} is no longer N - skipped.", row.RecordId);
                continue;
            }

            var started = Clock.GetUtcNow();
            try
            {
                await ShkrSql.ExecuteProcedureAsync(_connectionString, procedure, _options.CommandTimeoutSeconds, row.TranId, cancellationToken);
                processed++;
                var status = await ReadStatusAsync(row.RecordId, cancellationToken) ?? "(row gone)";
                statuses[status] = statuses.GetValueOrDefault(status) + 1;
                Logger.LogInformation(
                    "SapIntegrationScheduler: {Procedure} @TRAN_ID={TranId} ({TranType}, queue row {RecordId}) done in {Seconds:0.0} s, row status now {Status}.",
                    procedure, row.TranId, row.TranType, row.RecordId, (Clock.GetUtcNow() - started).TotalSeconds, status);
                if (status is "I" or "N")
                {
                    Logger.LogWarning(
                        "SapIntegrationScheduler: after {Procedure} the queue row {RecordId} is still {Status}; this document is not run again until a person sets that row to E.",
                        procedure, row.RecordId, status);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Logger.LogWarning(
                    "SapIntegrationScheduler: the app is stopping while {Procedure} @TRAN_ID={TranId} (queue row {RecordId}) runs. The row stays I (no automatic retry): " +
                    "check in SAP whether it was sent, then set the row to E to let it be queued again.",
                    procedure, row.TranId, row.RecordId);
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                Logger.LogError(
                    ex,
                    "SapIntegrationScheduler: {Procedure} @TRAN_ID={TranId} ({TranType}, queue row {RecordId}) FAILED: {Message}. The row stays I (no automatic retry): " +
                    "check in SAP whether it was sent, then set the row to E to let it be queued again.",
                    procedure, row.TranId, row.TranType, row.RecordId, ex.Message);
                await TryWriteErrorAsync(row.RecordId, $"SapIntegrationScheduler: {procedure} failed: {ex.Message}");
            }
        }

        var summary = new SapIntegrationRunSummary(true, rows.Count, processed, failed, notAllowed, blocked, statuses);
        Logger.Log(
            rows.Count > 0 ? LogLevel.Information : LogLevel.Debug,
            "SapIntegrationScheduler run: {Queued} N row(s), {Processed} run, {Failed} failed, {NotAllowed} not allowed, {Blocked} blocked by an I row; statuses after run: {Statuses}.",
            summary.Queued, summary.Processed, summary.Failed, summary.NotAllowed, summary.BlockedByStuckRow,
            statuses.Count == 0 ? "-" : string.Join(", ", statuses.Select(s => $"{s.Key}={s.Value}")));
        return summary;
    }

    private async Task<List<SapIntegrationQueueRow>> ReadQueuedRowsAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT q.record_id, q.wf_document_id, q.tran_id, q.tran_type, q.procedure_name
            FROM dbo.xx_integration_tbl q
            WHERE q.status = 'N'
              AND q.tran_id IS NOT NULL
              AND q.record_id = (SELECT MAX(x.record_id) FROM dbo.xx_integration_tbl x
                                 WHERE x.wf_document_id = q.wf_document_id)
              AND EXISTS (SELECT 1 FROM dbo.Workflow_Documents wd
                          WHERE wd.Id = q.wf_document_id AND wd.CurrentPendingStepId = q.wf_curr_step_id)
            ORDER BY q.record_id
            """;

        await using var connection = await ShkrSql.OpenAsync(_connectionString, cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<SapIntegrationQueueRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new SapIntegrationQueueRow(
                Convert.ToInt64(reader.GetValue(0)),
                reader.IsDBNull(1) ? null : Convert.ToInt64(reader.GetValue(1)),
                Convert.ToInt64(reader.GetValue(2)),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        }

        return rows;
    }

    private async Task<HashSet<long>> ReadStuckDocumentsAsync(CancellationToken cancellationToken)
    {
        const string sql = "SELECT DISTINCT wf_document_id FROM dbo.xx_integration_tbl WHERE status = 'I' AND wf_document_id IS NOT NULL";
        await using var connection = await ShkrSql.OpenAsync(_connectionString, cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var documents = new HashSet<long>();
        while (await reader.ReadAsync(cancellationToken))
        {
            documents.Add(Convert.ToInt64(reader.GetValue(0)));
        }

        return documents;
    }

    private async Task<bool> ClaimAsync(long recordId, CancellationToken cancellationToken)
    {
        const string sql = "UPDATE dbo.xx_integration_tbl SET status = 'I', last_update_date = GETDATE() WHERE record_id = @RecordId AND status = 'N'";
        await using var connection = await ShkrSql.OpenAsync(_connectionString, cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@RecordId", SqlDbType.BigInt).Value = recordId;
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private async Task<string?> ReadStatusAsync(long recordId, CancellationToken cancellationToken)
    {
        await using var connection = await ShkrSql.OpenAsync(_connectionString, cancellationToken);
        await using var command = new SqlCommand("SELECT status FROM dbo.xx_integration_tbl WHERE record_id = @RecordId", connection);
        command.Parameters.Add("@RecordId", SqlDbType.BigInt).Value = recordId;
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : Convert.ToString(value);
    }

    private async Task TryWriteErrorAsync(long recordId, string message)
    {
        try
        {
            const string sql = "UPDATE dbo.xx_integration_tbl SET error_msg = @Message, last_update_date = GETDATE() WHERE record_id = @RecordId AND status = 'I'";
            await using var connection = await ShkrSql.OpenAsync(_connectionString, CancellationToken.None);
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.Add("@Message", SqlDbType.NVarChar, -1).Value =
                message.Length > MaxErrorLength ? message[..MaxErrorLength] : message;
            command.Parameters.Add("@RecordId", SqlDbType.BigInt).Value = recordId;
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "SapIntegrationScheduler: could not write the error to queue row {RecordId}: {Message}", recordId, ex.Message);
        }
    }
}
