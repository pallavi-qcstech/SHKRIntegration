namespace SHKRIntegration.Models;

public sealed record StoredProcedureRunResult(
    string Procedure,
    bool Completed,
    string? Error,
    double DurationSeconds,
    IReadOnlyDictionary<string, int> StagingRowsOfThisCall,
    IReadOnlyList<StoredProcedureErrorLogEntry> ErrorLog,
    string? CheckError);

public sealed record StoredProcedureErrorLogEntry(
    DateTime? ErrorDate,
    int? ErrorNumber,
    string? ErrorProcedure,
    int? ErrorLine,
    string? ErrorMessage,
    string? ErrorDesc);
