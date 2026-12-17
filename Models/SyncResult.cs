using System.Text.Json.Serialization;

namespace SHKRIntegration.Models;

public sealed record SyncResult(int Fetched, int Staged, int Failed, IReadOnlyList<string> Errors)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SapDataSyncProcedureResult? StoredProcedure { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SkippedSameVersion { get; init; }
}
