using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using SHKRIntegration.Options;

namespace SHKRIntegration.Services.Scheduling;

public sealed record QueueRow(long RecordId, long? DocumentId, long TranId, string? TranType, string? ProcedureName);

public sealed record QueueRunSummary(
    bool LockTaken,
    int Queued,
    int Processed,
    int Failed,
    int NotAllowed,
    int BlockedByStuckRow,
    IReadOnlyDictionary<string, int> ResultStatuses,
    int ApprovalFailures);

public sealed class ShkrQueueProcessorService(
    IOptions<ShkrQueueProcessorOptions> queueOptions,
    IOptions<ShkrDatabaseOptions> databaseOptions,
    TimeProvider timeProvider,
    ILogger<ShkrQueueProcessorService> logger) : BackgroundService
{
    public const string LockResource = "SHKRIntegration_QueueProcessor";
    public const int MaxErrorLength = 4000;

    private readonly ShkrQueueProcessorOptions _options = queueOptions.Value;
    private readonly string _connectionString = databaseOptions.Value.ConnectionString;

    public static string NormalizeProcedureName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var value = name.Trim().Replace("[", string.Empty).Replace("]", string.Empty);
        if (value.StartsWith("dbo.", StringComparison.OrdinalIgnoreCase))
        {
            value = value[4..];
        }

        return value.Trim();
    }

    public static IReadOnlyList<string> Validate(ShkrQueueProcessorOptions options)
    {
        var errors = new List<string>();
        if (options.Interval < TimeSpan.FromMinutes(1))
        {
            errors.Add($"QueueProcessor:Interval {options.Interval} is shorter than 1 minute.");
        }

        if (options.CommandTimeoutSeconds < 30)
        {
            errors.Add($"QueueProcessor:CommandTimeoutSeconds {options.CommandTimeoutSeconds} is shorter than 30.");
        }

        if (NormalizeProcedureName(options.StartProcedure).Length == 0)
        {
            errors.Add("QueueProcessor:StartProcedure is empty.");
        }

        if (options.AllowedProcedures.Count == 0 || options.AllowedProcedures.Any(p => NormalizeProcedureName(p).Length == 0))
        {
            errors.Add("QueueProcessor:AllowedProcedures is empty or has an empty name.");
        }

        foreach (var name in options.AllowedProcedures.Concat(options.ApprovalProcedures).Append(options.StartProcedure))
        {
            var normalized = NormalizeProcedureName(name);
            if (normalized.Length > 0 && !normalized.All(c => char.IsLetterOrDigit(c) || c == '_'))
            {
                errors.Add($"QueueProcessor: procedure name '{name}' may only contain letters, digits and _.");
            }
        }

        return errors;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            logger.LogWarning("QueueProcessor is OFF (QueueProcessor:Enabled = false) - ProcessId: {ProcessId}", Environment.ProcessId);
            return;
        }

        var errors = Validate(_options);
        if (errors.Count > 0)
        {
            logger.LogError("QueueProcessor NOT started, settings are invalid: {Errors}", string.Join(" | ", errors));
            return;
        }

        logger.LogInformation(
            "QueueProcessor started - every {Interval}, start procedure {Start}, allowed: {Allowed}, approvals: {Approvals} - ProcessId: {ProcessId}",
            _options.Interval,
            NormalizeProcedureName(_options.StartProcedure),
            string.Join(", ", _options.AllowedProcedures.Select(NormalizeProcedureName)),
            _options.ApprovalProcedures.Count == 0 ? "none" : string.Join(", ", _options.ApprovalProcedures.Select(NormalizeProcedureName)),
            Environment.ProcessId);

        try
        {
            await Task.Delay(_options.StartupDelay, timeProvider, stoppingToken);
            using var timer = new PeriodicTimer(_options.Interval, timeProvider);
            do
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "QueueProcessor run failed: {Message}", ex.Message);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        logger.LogInformation("QueueProcessor stopping - ProcessId: {ProcessId}", Environment.ProcessId);
    }

    public async Task<QueueRunSummary> RunOnceAsync(CancellationToken cancellationToken)
    {
        await using var lockConnection = await OpenAsync(cancellationToken);
        if (!await TryTakeLockAsync(lockConnection, cancellationToken))
        {
            logger.LogWarning("QueueProcessor run skipped: another run (this or another process) still holds the lock {Lock}.", LockResource);
            return new QueueRunSummary(false, 0, 0, 0, 0, 0, new Dictionary<string, int>(), 0);
        }

        await ExecuteProcedureAsync(NormalizeProcedureName(_options.StartProcedure), null, cancellationToken);

        var allowed = _options.AllowedProcedures
            .Select(NormalizeProcedureName)
            .ToDictionary(p => p, p => p, StringComparer.OrdinalIgnoreCase);

        var rows = await ReadQueuedRowsAsync(cancellationToken);
        var stuckDocuments = await ReadStuckDocumentsAsync(cancellationToken);

        int processed = 0, failed = 0, notAllowed = 0, blocked = 0;
        var statuses = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!allowed.TryGetValue(NormalizeProcedureName(row.ProcedureName), out var procedure))
            {
                notAllowed++;
                logger.LogWarning(
                    "QueueProcessor: queue row {RecordId} ({TranType} {TranId}) names procedure '{Procedure}', which is not in QueueProcessor:AllowedProcedures - left at N.",
                    row.RecordId, row.TranType, row.TranId, row.ProcedureName);
                continue;
            }

            if (row.DocumentId is { } documentId && stuckDocuments.Contains(documentId))
            {
                blocked++;
                logger.LogWarning(
                    "QueueProcessor: queue row {RecordId} ({TranType} {TranId}) NOT run: document {DocumentId} has a row left at I by an earlier failed run. " +
                    "Check it in SAP and PMWeb first; set that I row to E to let it be queued again.",
                    row.RecordId, row.TranType, row.TranId, documentId);
                continue;
            }

            if (!await ClaimAsync(row.RecordId, cancellationToken))
            {
                logger.LogInformation("QueueProcessor: queue row {RecordId} is no longer N - skipped.", row.RecordId);
                continue;
            }

            var started = timeProvider.GetUtcNow();
            try
            {
                await ExecuteProcedureAsync(procedure, row.TranId, cancellationToken);
                processed++;
                var status = await ReadStatusAsync(row.RecordId, cancellationToken) ?? "(row gone)";
                statuses[status] = statuses.GetValueOrDefault(status) + 1;
                logger.LogInformation(
                    "QueueProcessor: {Procedure} @TRAN_ID={TranId} ({TranType}, queue row {RecordId}) done in {Seconds:0.0} s, row status now {Status}.",
                    procedure, row.TranId, row.TranType, row.RecordId, (timeProvider.GetUtcNow() - started).TotalSeconds, status);
                if (status is "I" or "N")
                {
                    logger.LogWarning(
                        "QueueProcessor: after {Procedure} the queue row {RecordId} is still {Status}; this document is not run again until a person sets that row to E.",
                        procedure, row.RecordId, status);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(
                    "QueueProcessor: the app is stopping while {Procedure} @TRAN_ID={TranId} (queue row {RecordId}) runs. The row stays I (no automatic retry): " +
                    "check in SAP whether it was sent, then set the row to E to let it be queued again.",
                    procedure, row.TranId, row.RecordId);
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                logger.LogError(
                    ex,
                    "QueueProcessor: {Procedure} @TRAN_ID={TranId} ({TranType}, queue row {RecordId}) FAILED: {Message}. The row stays I (no automatic retry): " +
                    "check in SAP whether it was sent, then set the row to E to let it be queued again.",
                    procedure, row.TranId, row.TranType, row.RecordId, ex.Message);
                await TryWriteErrorAsync(row.RecordId, $"QueueProcessor: {procedure} failed: {ex.Message}");
            }
        }

        var approvalFailures = 0;
        foreach (var approval in _options.ApprovalProcedures.Select(NormalizeProcedureName))
        {
            try
            {
                await ExecuteProcedureAsync(approval, null, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                approvalFailures++;
                logger.LogError(ex, "QueueProcessor: approval procedure {Procedure} FAILED: {Message}", approval, ex.Message);
            }
        }

        var summary = new QueueRunSummary(true, rows.Count, processed, failed, notAllowed, blocked, statuses, approvalFailures);
        var level = rows.Count > 0 || approvalFailures > 0 ? LogLevel.Information : LogLevel.Debug;
        logger.Log(
            level,
            "QueueProcessor run: {Queued} N row(s), {Processed} run, {Failed} failed, {NotAllowed} not allowed, {Blocked} blocked by an I row; statuses after run: {Statuses}; approval failures: {ApprovalFailures}.",
            summary.Queued, summary.Processed, summary.Failed, summary.NotAllowed, summary.BlockedByStuckRow,
            statuses.Count == 0 ? "-" : string.Join(", ", statuses.Select(s => $"{s.Key}={s.Value}")),
            summary.ApprovalFailures);
        return summary;
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static async Task<bool> TryTakeLockAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("sp_getapplock", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = LockResource;
        command.Parameters.Add("@LockMode", SqlDbType.VarChar, 32).Value = "Exclusive";
        command.Parameters.Add("@LockOwner", SqlDbType.VarChar, 32).Value = "Session";
        command.Parameters.Add("@LockTimeout", SqlDbType.Int).Value = 0;
        var result = command.Parameters.Add("@Result", SqlDbType.Int);
        result.Direction = ParameterDirection.ReturnValue;
        await command.ExecuteNonQueryAsync(cancellationToken);
        return (int)result.Value >= 0;
    }

    private async Task ExecuteProcedureAsync(string procedure, long? tranId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand("dbo." + procedure, connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = _options.CommandTimeoutSeconds
        };
        if (tranId is { } id)
        {
            command.Parameters.Add("@TRAN_ID", SqlDbType.BigInt).Value = id;
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<List<QueueRow>> ReadQueuedRowsAsync(CancellationToken cancellationToken)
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

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<QueueRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new QueueRow(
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
        await using var connection = await OpenAsync(cancellationToken);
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
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@RecordId", SqlDbType.BigInt).Value = recordId;
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private async Task<string?> ReadStatusAsync(long recordId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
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
            await using var connection = await OpenAsync(CancellationToken.None);
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.Add("@Message", SqlDbType.NVarChar, -1).Value =
                message.Length > MaxErrorLength ? message[..MaxErrorLength] : message;
            command.Parameters.Add("@RecordId", SqlDbType.BigInt).Value = recordId;
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "QueueProcessor: could not write the error to queue row {RecordId}: {Message}", recordId, ex.Message);
        }
    }
}
