using System.Data;
using Microsoft.Data.SqlClient;

namespace SHKRIntegration.Services.Scheduling;

public static class ShkrSqlAppLock
{
    public static async Task<bool> TryTakeAsync(SqlConnection connection, string resource, int waitMilliseconds, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("sp_getapplock", connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = waitMilliseconds / 1000 + 30
        };
        command.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = resource;
        command.Parameters.Add("@LockMode", SqlDbType.VarChar, 32).Value = "Exclusive";
        command.Parameters.Add("@LockOwner", SqlDbType.VarChar, 32).Value = "Session";
        command.Parameters.Add("@LockTimeout", SqlDbType.Int).Value = waitMilliseconds;
        var result = command.Parameters.Add("@Result", SqlDbType.Int);
        result.Direction = ParameterDirection.ReturnValue;
        await command.ExecuteNonQueryAsync(cancellationToken);
        return (int)result.Value >= 0;
    }

    public static async Task ReleaseAsync(SqlConnection connection, string resource)
    {
        await using var command = new SqlCommand("sp_releaseapplock", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = resource;
        command.Parameters.Add("@LockOwner", SqlDbType.VarChar, 32).Value = "Session";
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }
}
