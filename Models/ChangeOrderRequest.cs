using System.Text.Json.Serialization;

namespace SHKRIntegration.Models;

public sealed class ChangeOrderRequest
{
    [JsonPropertyName("PoNumber")] public string PoNumber { get; set; } = string.Empty;
    [JsonPropertyName("CompCode")] public string CompCode { get; set; } = string.Empty;
    [JsonPropertyName("DocType")] public string DocType { get; set; } = string.Empty;
    [JsonPropertyName("Vendor")] public string Vendor { get; set; } = string.Empty;
    [JsonPropertyName("PurchOrg")] public string PurchOrg { get; set; } = string.Empty;
    [JsonPropertyName("PurGroup")] public string PurGroup { get; set; } = string.Empty;
    [JsonPropertyName("Currency")] public string Currency { get; set; } = string.Empty;
    [JsonPropertyName("POITEMSet")] public List<PoItemSetItem> PoItemSet { get; set; } = [];
    [JsonPropertyName("POACCOUNTSet")] public List<PoAccountSetItem> PoAccountSet { get; set; } = [];
    [JsonPropertyName("POLIMITSSet")] public List<PoLimitSetItem> PoLimitSet { get; set; } = [];
}

public sealed record ChangeOrderResult(bool Success, string? PoNumber, string? ErrorMessage);
