namespace SHKRIntegration.Models;

public sealed record SapDataSyncProcedureResult(
    string Procedure,
    bool Completed,
    string? Error,
    double DurationSeconds,
    IReadOnlyDictionary<string, int> StagingRowsOfThisCall,
    IReadOnlyList<SapDataSyncErrorLogEntry> ErrorLog,
    string? CheckError);

public sealed record SapDataSyncErrorLogEntry(
    DateTime? ErrorDate,
    int? ErrorNumber,
    string? ErrorProcedure,
    int? ErrorLine,
    string? ErrorMessage,
    string? ErrorDesc);
