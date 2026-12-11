using SHKRIntegration.Models;

namespace SHKRIntegration.Services.Scheduling;

public static class SyncStepClassifier
{
    public static (SyncStepOutcome Outcome, string Message) Classify(ISyncStep step, SyncStepRunResult run)
    {
        if (run.LockBusy)
        {
            return (SyncStepOutcome.Skipped, $"a manual {step.Name} run is in progress (lock held)");
        }

        if (run.Result is null)
        {
            return (SyncStepOutcome.Failed, run.SapError ?? "no result");
        }

        var result = run.Result;
        var sp = result.StoredProcedure;
        var eRows = CountErrorRows(sp?.StagingRowsOfThisCall);
        var counts = $"fetched {result.Fetched}, staged {result.Staged}, failed {result.Failed}, E rows {eRows}"
            + (result.SkippedSameVersion is > 0 ? $", same version skipped {result.SkippedSameVersion}" : string.Empty);

        if (sp is null || !sp.Completed || sp.Error is not null)
        {
            return (SyncStepOutcome.Failed, $"{step.ProcedureName} failed: {sp?.Error ?? "not run"} ({counts})");
        }

        if (run.SapError is not null)
        {
            return (SyncStepOutcome.Failed, $"SAP call failed: {run.SapError} ({counts})");
        }

        var duplicateKeys = WbsDuplicateKeyErrors(step, run);
        if (duplicateKeys.Count > 0)
        {
            return (SyncStepOutcome.Failed,
                $"{step.ProcedureName} wrote {duplicateKeys.Count} duplicate key error(s) to xx_int_ErrorLog; its WBS section did not run ({counts})");
        }

        if (result.Failed > 0 && step.Name != SyncStepNames.Vendor)
        {
            return (SyncStepOutcome.Failed, $"{result.Failed} record(s) could not be staged ({counts})");
        }

        if (result.Failed > 0 || eRows > 0 || sp.ErrorLog.Count > 0 || sp.CheckError is not null)
        {
            var extra = sp.ErrorLog.Count > 0 ? $"; {sp.ErrorLog.Count} xx_int_ErrorLog row(s)" : string.Empty;
            extra += sp.CheckError is not null ? $"; {sp.CheckError}" : string.Empty;
            return (SyncStepOutcome.Warning, counts + extra);
        }

        return (SyncStepOutcome.Good, counts);
    }

    public static IReadOnlyList<StoredProcedureErrorLogEntry> WbsDuplicateKeyErrors(ISyncStep step, SyncStepRunResult run) =>
        step.Name == SyncStepNames.Wbs && run.Result?.StoredProcedure is { } sp
            ? sp.ErrorLog
                .Where(e => e.ErrorNumber is 2601 or 2627
                    && (e.ErrorProcedure is null || e.ErrorProcedure.Contains("SAPCOSTCODE", StringComparison.OrdinalIgnoreCase)))
                .ToList()
            : [];

    public static int CountErrorRows(IReadOnlyDictionary<string, int>? statusCounts) =>
        statusCounts is null
            ? 0
            : statusCounts.Where(kv => kv.Key.Contains('E', StringComparison.Ordinal)).Sum(kv => kv.Value);
}
