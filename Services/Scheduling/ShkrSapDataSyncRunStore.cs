using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using SHKRIntegration.Models;
using SHKRIntegration.Options;

namespace SHKRIntegration.Services.Scheduling;

public interface ISapDataSyncRunStore
{
    Task<bool> TableExistsAsync(CancellationToken cancellationToken);

    Task<int> PeekNextCycleRunIdAsync(CancellationToken cancellationToken);

    Task<SapDataSyncRunStarted> StartStepAsync(SapDataSyncRunStart start, CancellationToken cancellationToken);

    Task<SapDataSyncRunStarted> InsertSkippedAsync(SapDataSyncRunStart start, string summary, CancellationToken cancellationToken);

    Task FinishStepAsync(
        long recordId, SapDataSyncStepOutcome outcome, DateTime? windowFrom, DateTime? windowTo,
        SyncResult? result, string summary, CancellationToken cancellationToken);

    Task<DateTime?> GetLastGoodSyncToDateAsync(string integrationName, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> MarkInterruptedAsync(CancellationToken cancellationToken);

    Task<bool> HasCycleRunSinceAsync(string cycleName, DateTime sinceUtc, CancellationToken cancellationToken);
}

public sealed class ShkrSapDataSyncRunStore(IOptions<ShkrDatabaseOptions> databaseOptions) : ISapDataSyncRunStore
{
    public const string TableName = "dbo.xx_int_data_sync_schdlr_tbl";
    public const string InterruptedMessage = "interrupted: the app stopped or recycled while this integration was running";

    private const int MaxSummaryLength = 2000;

    private readonly string _connectionString = databaseOptions.Value.ConnectionString;

    public async Task<bool> TableExistsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand($"SELECT CASE WHEN OBJECT_ID('{TableName}', 'U') IS NULL THEN 0 ELSE 1 END", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    public async Task<int> PeekNextCycleRunIdAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand($"SELECT ISNULL(MAX(cycle_run_id), 0) + 1 FROM {TableName}", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    public Task<SapDataSyncRunStarted> StartStepAsync(SapDataSyncRunStart start, CancellationToken cancellationToken) =>
        InsertAsync(start, SapDataSyncStepOutcomeCodes.Running, endNow: false, summary: null, cancellationToken);

    public Task<SapDataSyncRunStarted> InsertSkippedAsync(SapDataSyncRunStart start, string summary, CancellationToken cancellationToken) =>
        InsertAsync(start, SapDataSyncStepOutcomeCodes.Skipped, endNow: true, summary, cancellationToken);

    public async Task FinishStepAsync(
        long recordId, SapDataSyncStepOutcome outcome, DateTime? windowFrom, DateTime? windowTo,
        SyncResult? result, string summary, CancellationToken cancellationToken)
    {
        var sql = $"""
            UPDATE {TableName}
            SET run_status = @RunStatus, end_time_utc = SYSUTCDATETIME(),
                sync_from_date = COALESCE(@SyncFromDate, sync_from_date), sync_to_date = @SyncToDate,
                records_from_sap = @FromSap, records_staged = @Staged, records_unchanged = @Unchanged,
                records_not_staged = @NotStaged, records_in_error = @InError,
                summary = @Summary
            WHERE record_id = @RecordId
            """;

        var sp = result?.StoredProcedure;

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@RecordId", SqlDbType.BigInt).Value = recordId;
        command.Parameters.Add("@RunStatus", SqlDbType.NVarChar, 10).Value = outcome.ToRunStatus();
        command.Parameters.Add("@SyncFromDate", SqlDbType.Date).Value = (object?)windowFrom?.Date ?? DBNull.Value;
        command.Parameters.Add("@SyncToDate", SqlDbType.Date).Value = (object?)windowTo?.Date ?? DBNull.Value;
        command.Parameters.Add("@FromSap", SqlDbType.Int).Value = (object?)result?.Fetched ?? DBNull.Value;
        command.Parameters.Add("@Staged", SqlDbType.Int).Value = (object?)result?.Staged ?? DBNull.Value;
        command.Parameters.Add("@Unchanged", SqlDbType.Int).Value = (object?)result?.SkippedSameVersion ?? DBNull.Value;
        command.Parameters.Add("@NotStaged", SqlDbType.Int).Value = (object?)result?.Failed ?? DBNull.Value;
        command.Parameters.Add("@InError", SqlDbType.Int).Value =
            sp is null ? DBNull.Value : SapDataSyncStepClassifier.CountErrorRows(sp.StagingRowsOfThisCall);
        command.Parameters.Add("@Summary", SqlDbType.NVarChar, MaxSummaryLength).Value = Truncate(summary);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<DateTime?> GetLastGoodSyncToDateAsync(string integrationName, CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT MAX(sync_to_date) FROM {TableName}
            WHERE integration_name = @IntegrationName AND run_status IN ('{SapDataSyncStepOutcomeCodes.Success}', '{SapDataSyncStepOutcomeCodes.Warning}')
            """;

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@IntegrationName", SqlDbType.NVarChar, 30).Value = integrationName;

        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is DateTime date ? date : null;
    }

    public async Task<IReadOnlyList<string>> MarkInterruptedAsync(CancellationToken cancellationToken)
    {
        var sql = $"""
            UPDATE {TableName}
            SET run_status = '{SapDataSyncStepOutcomeCodes.Failed}',
                end_time_utc = SYSUTCDATETIME(),
                summary = @Summary
            OUTPUT CONCAT(INSERTED.integration_name, ' (record ', INSERTED.record_id, ', cycle run ', INSERTED.cycle_run_id,
                          ', started ', CONVERT(varchar(19), INSERTED.start_time_utc, 120), ' UTC) -> ', INSERTED.run_status)
            WHERE run_status = '{SapDataSyncStepOutcomeCodes.Running}'
            """;

        var marked = new List<string>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@Summary", SqlDbType.NVarChar, MaxSummaryLength).Value = InterruptedMessage;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            marked.Add(reader.GetString(0));
        }

        return marked;
    }

    public async Task<bool> HasCycleRunSinceAsync(string cycleName, DateTime sinceUtc, CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM {TableName} WHERE cycle_name = @CycleName AND start_time_utc >= @SinceUtc) THEN 1 ELSE 0 END
            """;

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@CycleName", SqlDbType.NVarChar, 50).Value = cycleName;
        command.Parameters.Add("@SinceUtc", SqlDbType.DateTime2).Value = sinceUtc;

        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private async Task<SapDataSyncRunStarted> InsertAsync(
        SapDataSyncRunStart start, string runStatus, bool endNow, string? summary, CancellationToken cancellationToken)
    {
        var cycleRunId = start.CycleRunId is null
            ? $"(SELECT ISNULL(MAX(cycle_run_id), 0) + 1 FROM {TableName} WITH (UPDLOCK, HOLDLOCK))"
            : "@CycleRunId";

        var sql = $"""
            INSERT INTO {TableName}
                (cycle_run_id, cycle_name, integration_name, start_reason, sync_from_date, start_time_utc, end_time_utc, run_status, summary)
            OUTPUT INSERTED.record_id, INSERTED.cycle_run_id
            SELECT {cycleRunId}, @CycleName, @IntegrationName, @StartReason, @SyncFromDate, SYSUTCDATETIME(),
                   CASE WHEN @EndNow = 1 THEN SYSUTCDATETIME() END, @RunStatus, @Summary
            """;

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.Add("@CycleRunId", SqlDbType.Int).Value = (object?)start.CycleRunId ?? DBNull.Value;
        command.Parameters.Add("@CycleName", SqlDbType.NVarChar, 50).Value = start.CycleName;
        command.Parameters.Add("@IntegrationName", SqlDbType.NVarChar, 30).Value = start.IntegrationName;
        command.Parameters.Add("@StartReason", SqlDbType.NVarChar, 10).Value = start.StartReason;
        command.Parameters.Add("@SyncFromDate", SqlDbType.Date).Value = (object?)start.WindowFrom?.Date ?? DBNull.Value;
        command.Parameters.Add("@EndNow", SqlDbType.Bit).Value = endNow;
        command.Parameters.Add("@RunStatus", SqlDbType.NVarChar, 10).Value = runStatus;
        command.Parameters.Add("@Summary", SqlDbType.NVarChar, MaxSummaryLength).Value =
            summary is null ? DBNull.Value : Truncate(summary);

        SapDataSyncRunStarted started;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            started = new SapDataSyncRunStarted(reader.GetInt64(0), reader.GetInt32(1));
        }

        await transaction.CommitAsync(cancellationToken);
        return started;
    }

    private static string Truncate(string text) => text.Length > MaxSummaryLength ? text[..MaxSummaryLength] : text;

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }
}
