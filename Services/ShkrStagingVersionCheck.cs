using System.Data;
using Microsoft.Data.SqlClient;

namespace SHKRIntegration.Services;

public static class ShkrStagingVersionCheck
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
