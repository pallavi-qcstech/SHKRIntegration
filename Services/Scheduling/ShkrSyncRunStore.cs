using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using SHKRIntegration.Models;
using SHKRIntegration.Options;

namespace SHKRIntegration.Services.Scheduling;

public interface ISyncRunStore
{
    Task<bool> TableExistsAsync(CancellationToken cancellationToken);

    Task<long> StartStepAsync(SyncRunStart start, CancellationToken cancellationToken);

    Task FinishStepAsync(
        long id, SyncStepOutcome outcome, DateTime? windowFrom, DateTime? windowTo,
        SyncResult? result, string message, CancellationToken cancellationToken);

    Task<DateTime?> GetLastGoodWindowToAsync(string stepName, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> MarkInterruptedAsync(CancellationToken cancellationToken);

    Task<bool> HasCycleRunSinceAsync(string cycleName, DateTime sinceUtc, CancellationToken cancellationToken);
}

public sealed class ShkrSyncRunStore(IOptions<ShkrDatabaseOptions> databaseOptions) : ISyncRunStore
{
    public const string TableName = "dbo.xx_int_sync_run_tbl";
    public const string InterruptedMessage = "interrupted: the app stopped or recycled while this step was running";

    private const int MaxMessageLength = 2000;

    private readonly string _connectionString = databaseOptions.Value.ConnectionString;

    public async Task<bool> TableExistsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand($"SELECT CASE WHEN OBJECT_ID('{TableName}', 'U') IS NULL THEN 0 ELSE 1 END", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    public async Task<long> StartStepAsync(SyncRunStart start, CancellationToken cancellationToken)
    {
        var sql = $"""
            INSERT INTO {TableName}
                (cycle_run_id, cycle_name, job_name, step_name, trigger_type, window_from, started_utc, outcome, process_id)
            OUTPUT INSERTED.id
            VALUES (@CycleRunId, @CycleName, @JobName, @StepName, @TriggerType, @WindowFrom, SYSUTCDATETIME(), 'R', @ProcessId)
            """;

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@CycleRunId", SqlDbType.UniqueIdentifier).Value = start.CycleRunId;
        command.Parameters.Add("@CycleName", SqlDbType.NVarChar, 50).Value = start.CycleName;
        command.Parameters.Add("@JobName", SqlDbType.NVarChar, 50).Value = start.JobName;
        command.Parameters.Add("@StepName", SqlDbType.NVarChar, 30).Value = start.StepName;
        command.Parameters.Add("@TriggerType", SqlDbType.NVarChar, 10).Value = start.TriggerType;
        command.Parameters.Add("@WindowFrom", SqlDbType.Date).Value = (object?)start.WindowFrom?.Date ?? DBNull.Value;
        command.Parameters.Add("@ProcessId", SqlDbType.Int).Value = Environment.ProcessId;

        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async Task FinishStepAsync(
        long id, SyncStepOutcome outcome, DateTime? windowFrom, DateTime? windowTo,
        SyncResult? result, string message, CancellationToken cancellationToken)
    {
        var sql = $"""
            UPDATE {TableName}
            SET outcome = @Outcome, ended_utc = SYSUTCDATETIME(),
                window_from = COALESCE(@WindowFrom, window_from), window_to = @WindowTo,
                fetched = @Fetched, staged = @Staged, failed = @Failed, e_rows = @ERows,
                skipped_same_version = @Skipped, sp_completed = @SpCompleted, sp_seconds = @SpSeconds,
                message = @Message
            WHERE id = @Id
            """;

        var sp = result?.StoredProcedure;

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@Id", SqlDbType.BigInt).Value = id;
        command.Parameters.Add("@Outcome", SqlDbType.Char, 1).Value = outcome.ToCode().ToString();
        command.Parameters.Add("@WindowFrom", SqlDbType.Date).Value = (object?)windowFrom?.Date ?? DBNull.Value;
        command.Parameters.Add("@WindowTo", SqlDbType.Date).Value = (object?)windowTo?.Date ?? DBNull.Value;
        command.Parameters.Add("@Fetched", SqlDbType.Int).Value = (object?)result?.Fetched ?? DBNull.Value;
        command.Parameters.Add("@Staged", SqlDbType.Int).Value = (object?)result?.Staged ?? DBNull.Value;
        command.Parameters.Add("@Failed", SqlDbType.Int).Value = (object?)result?.Failed ?? DBNull.Value;
        command.Parameters.Add("@ERows", SqlDbType.Int).Value =
            sp is null ? DBNull.Value : SyncStepClassifier.CountErrorRows(sp.StagingRowsOfThisCall);
        command.Parameters.Add("@Skipped", SqlDbType.Int).Value = (object?)result?.SkippedSameVersion ?? DBNull.Value;
        command.Parameters.Add("@SpCompleted", SqlDbType.Bit).Value = (object?)sp?.Completed ?? DBNull.Value;
        command.Parameters.Add("@SpSeconds", SqlDbType.Decimal).Value = (object?)(sp is null ? null : (decimal)sp.DurationSeconds) ?? DBNull.Value;
        command.Parameters["@SpSeconds"].Precision = 9;
        command.Parameters["@SpSeconds"].Scale = 1;
        command.Parameters.Add("@Message", SqlDbType.NVarChar, MaxMessageLength).Value =
            message.Length > MaxMessageLength ? message[..MaxMessageLength] : message;

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<DateTime?> GetLastGoodWindowToAsync(string stepName, CancellationToken cancellationToken)
    {
        var sql = $"SELECT MAX(window_to) FROM {TableName} WHERE step_name = @StepName AND outcome IN ('G', 'W')";

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@StepName", SqlDbType.NVarChar, 30).Value = stepName;

        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is DateTime date ? date : null;
    }

    public async Task<IReadOnlyList<string>> MarkInterruptedAsync(CancellationToken cancellationToken)
    {
        var sql = $"""
            UPDATE {TableName}
            SET outcome = 'F',
                ended_utc = SYSUTCDATETIME(),
                message = @Message
            OUTPUT CONCAT(INSERTED.step_name, ' (run id ', INSERTED.id, ', started ', CONVERT(varchar(19), INSERTED.started_utc, 120), ' UTC) -> ', INSERTED.outcome)
            WHERE outcome = 'R'
            """;

        var marked = new List<string>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@Message", SqlDbType.NVarChar, MaxMessageLength).Value = InterruptedMessage;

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
                SELECT 1 FROM {TableName} WHERE cycle_name = @CycleName AND started_utc >= @SinceUtc) THEN 1 ELSE 0 END
            """;

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@CycleName", SqlDbType.NVarChar, 50).Value = cycleName;
        command.Parameters.Add("@SinceUtc", SqlDbType.DateTime2).Value = sinceUtc;

        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }
}
