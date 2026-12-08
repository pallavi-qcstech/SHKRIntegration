using System.Text.Json.Serialization;

namespace SHKRIntegration.Models;

public sealed class PoInvoiceHeader
{
    public long RecordId { get; set; }
    public string? PoNumber { get; set; }
    public string? TestRun { get; set; }
}

public sealed class PoInvoiceLine
{
    public long RecordId { get; set; }
    public long HdrRecordId { get; set; }
    public string? PoItem { get; set; }
    public string? ShortText { get; set; }
    public string? ExtLine { get; set; }
    public decimal? Quantity { get; set; }
    public DateTime? PostDate { get; set; }
    public DateTime? DocDate { get; set; }
    public DateTime? RefDate { get; set; }
    public DateTime? Begdate { get; set; }
    public DateTime? Enddate { get; set; }
    public string? ExtNumber { get; set; }
    public string? RefDocNo { get; set; }
    public string? Acceptance { get; set; }
    public string? AutoInvoice { get; set; }
    public string? FinEntry { get; set; }
    public string? Location { get; set; }
    public string? PersonInt { get; set; }
    public string? PersonExt { get; set; }
    public string? SapSheetNo { get; set; }
}

public sealed class CreateServiceEntrySheetRequest
{
    [JsonPropertyName("PoNumber")] public string PoNumber { get; set; } = string.Empty;
    [JsonPropertyName("PoItem")] public string PoItem { get; set; } = string.Empty;

    [JsonPropertyName("ShortText")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ShortText { get; set; }

    [JsonPropertyName("Acceptance")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Acceptance { get; set; }

    [JsonPropertyName("AutoInvoice")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AutoInvoice { get; set; }

    [JsonPropertyName("TestRun")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TestRun { get; set; }

    [JsonPropertyName("PostDate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PostDate { get; set; }

    [JsonPropertyName("DocDate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DocDate { get; set; }

    [JsonPropertyName("RefDate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RefDate { get; set; }

    [JsonPropertyName("Begdate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Begdate { get; set; }

    [JsonPropertyName("Enddate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Enddate { get; set; }

    [JsonPropertyName("ExtNumber")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExtNumber { get; set; }

    [JsonPropertyName("RefDocNo")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RefDocNo { get; set; }

    [JsonPropertyName("Location")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Location { get; set; }

    [JsonPropertyName("PersonInt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PersonInt { get; set; }

    [JsonPropertyName("PersonExt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PersonExt { get; set; }

    [JsonPropertyName("FinEntry")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FinEntry { get; set; }

    [JsonPropertyName("ESSRVSet")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ServiceEntryLineItem>? EsSrvSet { get; set; }

    [JsonPropertyName("ESRETURNSet")] public List<object> EsReturnSet { get; set; } = [];
}

public sealed class ServiceEntryLineItem
{
    [JsonPropertyName("ExtLine")] public string ExtLine { get; set; } = string.Empty;
    [JsonPropertyName("Quantity")] public string Quantity { get; set; } = string.Empty;
}

public sealed class CreateServiceEntrySheetResponseBody
{
    [JsonPropertyName("SheetNo")] public string? SheetNo { get; set; }
    [JsonPropertyName("InvDocNo")] public string? InvDocNo { get; set; }
    [JsonPropertyName("InvYear")] public string? InvYear { get; set; }
    [JsonPropertyName("PckgNo")] public string? PckgNo { get; set; }
    [JsonPropertyName("ESRETURNSet")] public ODataResultSet<SapReturnMessage>? EsReturnSet { get; set; }
}

public sealed record PoInvoiceLineResult(
    long RecordId,
    string? PoItem,
    string Status,
    string? SheetNo,
    string? InvDocNo,
    string? InvYear,
    string? PckgNo,
    string? Message);

public sealed record PoInvoiceCreateResult(
    long HdrRecordId,
    string? PoNumber,
    string Status,
    bool Success,
    string? ErrorMessage,
    IReadOnlyList<PoInvoiceLineResult> Lines);
