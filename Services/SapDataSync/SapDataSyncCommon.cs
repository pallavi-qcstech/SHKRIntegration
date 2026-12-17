using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;
using SHKRIntegration.Models;

namespace SHKRIntegration.Services.SapDataSync;

public static class ShkrSapDataSyncRunLock
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.OrdinalIgnoreCase);

    public static IDisposable? TryAcquire(string syncName)
    {
        var semaphore = Locks.GetOrAdd(syncName, _ => new SemaphoreSlim(1, 1));
        return semaphore.Wait(0) ? new Releaser(semaphore) : null;
    }

    public static string AlreadyRunningMessage(string syncName) =>
        $"A {syncName} sync is already running. Try again when it has finished.";

    private sealed class Releaser(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                semaphore.Release();
            }
        }
    }
}

public static class ShkrSapDataSyncSameVersionCheck
{
    public static string BuildSql(string headerTable, string numberColumn) =>
        $"""
        SELECT CASE WHEN EXISTS (
            SELECT 1 FROM {headerTable}
            WHERE {numberColumn} = @Number
              AND LastUpdateDateTime = CAST(@LastUpdateDateTime AS datetime2)
              AND process_status IN ('N', 'S')) THEN 1 ELSE 0 END
        """;

    public static async Task<bool> IsSameVersionStagedAsync(
        string connectionString, string headerTable, string numberColumn,
        string number, DateTime? lastUpdateDateTime, CancellationToken cancellationToken = default)
    {
        if (lastUpdateDateTime is null || string.IsNullOrEmpty(number))
        {
            return false;
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(BuildSql(headerTable, numberColumn), connection);
        command.Parameters.Add("@Number", SqlDbType.NVarChar, Math.Max(10, number.Length)).Value = number;
        command.Parameters.Add("@LastUpdateDateTime", SqlDbType.DateTime).Value = lastUpdateDateTime.Value;

        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }
}

public sealed record SapDataSyncStagingRows(string Table, string StatusExpression, IReadOnlyCollection<long> RecordIds);

public static class ShkrSapDataSyncProcedureRunner
{
    public const int CommandTimeoutSeconds = 600;

    private const int MaxErrorLogRows = 50;
    private const int IdBatchSize = 1000;
    private const string ErrorColumnName = "Message";

    public static async Task<SapDataSyncProcedureResult> RunAsync(
        string connectionString,
        string procedureName,
        SapDataSyncStagingRows stagingRows,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        DateTime? startedAt = null;
        string? error = null;
        var completed = false;

        logger.LogInformation("Running {ProcedureName} for {Count} staging row(s) of this call.", procedureName, stagingRows.RecordIds.Count);

        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);

            await using (var clockCmd = new SqlCommand("SELECT SYSDATETIME()", connection))
            {
                startedAt = (DateTime)(await clockCmd.ExecuteScalarAsync(cancellationToken))!;
            }

            await using var command = new SqlCommand(procedureName, connection)
            {
                CommandType = CommandType.StoredProcedure,
                CommandTimeout = CommandTimeoutSeconds
            };

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            do
            {
                if (reader.FieldCount == 0)
                {
                    continue;
                }

                var firstColumn = reader.GetName(0);
                var rows = 0;
                while (await reader.ReadAsync(cancellationToken))
                {
                    rows++;
                    if (string.Equals(firstColumn, ErrorColumnName, StringComparison.OrdinalIgnoreCase) && error is null)
                    {
                        error = reader.IsDBNull(0) ? "(empty message)" : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture);
                    }
                }

                logger.LogDebug("{ProcedureName} returned a result set (first column '{Column}', {Rows} row(s)).", procedureName, firstColumn, rows);
            }
            while (await reader.NextResultAsync(cancellationToken));

            completed = error is null;
        }
        catch (SqlException ex)
        {
            error = $"The call to {procedureName} failed: {ex.Message}";
        }

        stopwatch.Stop();

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var errorLog = new List<SapDataSyncErrorLogEntry>();
        string? checkError = null;

        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);

            await ReadStagingCountsAsync(connection, stagingRows, counts, cancellationToken);

            if (startedAt is not null)
            {
                await ReadErrorLogAsync(connection, startedAt.Value, errorLog, cancellationToken);
            }
        }
        catch (SqlException ex)
        {
            checkError = $"The check after {procedureName} failed: {ex.Message}";
        }

        var result = new SapDataSyncProcedureResult(
            procedureName,
            completed,
            error,
            Math.Round(stopwatch.Elapsed.TotalSeconds, 1),
            counts,
            errorLog,
            checkError);

        if (error is not null || checkError is not null || errorLog.Count > 0)
        {
            logger.LogError(
                "{ProcedureName} finished with problems after {Seconds} s: error {Error}; check error {CheckError}; {ErrorLogCount} xx_int_ErrorLog row(s); staging rows {Counts}.",
                procedureName, result.DurationSeconds, error, checkError, errorLog.Count, FormatCounts(counts));
        }
        else
        {
            logger.LogInformation(
                "{ProcedureName} completed in {Seconds} s; staging rows of this call {Counts}.",
                procedureName, result.DurationSeconds, FormatCounts(counts));
        }

        return result;
    }

    private static async Task ReadStagingCountsAsync(
        SqlConnection connection, SapDataSyncStagingRows stagingRows, Dictionary<string, int> counts, CancellationToken cancellationToken)
    {
        if (stagingRows.RecordIds.Count == 0)
        {
            return;
        }

        await using (var create = new SqlCommand("CREATE TABLE #call_ids (record_id bigint NOT NULL PRIMARY KEY)", connection))
        {
            await create.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var batch in stagingRows.RecordIds.Distinct().Chunk(IdBatchSize))
        {
            var values = string.Join(",", batch.Select(id => $"({id.ToString(CultureInfo.InvariantCulture)})"));
            await using var insert = new SqlCommand($"INSERT INTO #call_ids (record_id) VALUES {values}", connection);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        var sql = $"""
            SELECT ISNULL({stagingRows.StatusExpression}, '(null)') AS status, COUNT(*) AS rows_
            FROM {stagingRows.Table} t
            INNER JOIN #call_ids c ON c.record_id = t.record_id
            GROUP BY ISNULL({stagingRows.StatusExpression}, '(null)')
            ORDER BY 1
            """;

        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            counts[reader.GetString(0)] = reader.GetInt32(1);
        }
    }

    private static async Task ReadErrorLogAsync(
        SqlConnection connection, DateTime startedAt, List<SapDataSyncErrorLogEntry> errorLog, CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT TOP ({MaxErrorLogRows}) ErrorDate, ErrorNumber, ErrorProcedure, ErrorLine, ErrorMessage, ErrorDesc
            FROM dbo.xx_int_ErrorLog
            WHERE ErrorDate >= DATEADD(SECOND, -1, @StartedAt)
            ORDER BY ErrorDate
            """;

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@StartedAt", SqlDbType.DateTime2).Value = startedAt;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            errorLog.Add(new SapDataSyncErrorLogEntry(
                reader.IsDBNull(0) ? null : Convert.ToDateTime(reader.GetValue(0), CultureInfo.InvariantCulture),
                reader.IsDBNull(1) ? null : Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture),
                reader.IsDBNull(2) ? null : Convert.ToString(reader.GetValue(2), CultureInfo.InvariantCulture),
                reader.IsDBNull(3) ? null : Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture),
                reader.IsDBNull(4) ? null : Convert.ToString(reader.GetValue(4), CultureInfo.InvariantCulture),
                reader.IsDBNull(5) ? null : Convert.ToString(reader.GetValue(5), CultureInfo.InvariantCulture)));
        }
    }

    private static string FormatCounts(IReadOnlyDictionary<string, int> counts) =>
        counts.Count == 0 ? "none" : string.Join(", ", counts.Select(c => $"{c.Key}={c.Value}"));
}
