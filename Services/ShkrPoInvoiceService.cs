using System.Globalization;
using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using SHKRIntegration.Extensions;
using SHKRIntegration.Models;
using SHKRIntegration.Options;

namespace SHKRIntegration.Services;

public sealed class ShkrPoInvoiceService(
    IHttpClientFactory httpClientFactory,
    IOptions<ShkrSapApiOptions> shkrSapOptions,
    IOptions<ShkrDatabaseOptions> databaseOptions,
    ILogger<ShkrPoInvoiceService> logger)
{
    public const string ShkrSapClientName = "ShkrSapPoInvoice";

    public const string StatusNew = "N";
    public const string StatusSuccess = "S";
    public const string StatusNoInvoice = "W";
    public const string StatusError = "E";
    public const string StatusTestRun = "T";

    private const int ErrorMsgMaxLength = 2000;

    private static readonly SemaphoreSlim RunLock = new(1, 1);

    private static readonly JsonSerializerOptions RequestSerializerOptions = new(JsonSerializerDefaults.General)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly ShkrSapApiOptions _options = shkrSapOptions.Value;
    private readonly ShkrDatabaseOptions _databaseOptions = databaseOptions.Value;

    public async Task<PoInvoiceCreateResult> CreateAsync(long recordId, CancellationToken cancellationToken = default)
    {
        await RunLock.WaitAsync(cancellationToken);
        try
        {
            return await CreateLockedAsync(recordId, cancellationToken);
        }
        finally
        {
            RunLock.Release();
        }
    }

    private async Task<PoInvoiceCreateResult> CreateLockedAsync(long recordId, CancellationToken cancellationToken)
    {
        var header = await GetHeaderAsync(recordId, cancellationToken)
            ?? throw new ArgumentException(
                $"No PO Invoice header found for record_id {recordId} with process_status = 'N'.");

        var lines = await GetLinesAsync(header.RecordId, cancellationToken);
        if (lines.Count == 0)
        {
            throw new ArgumentException($"PO Invoice header {header.RecordId} has no lines with process_status = 'N'.");
        }

        var checkErrors = lines
            .Select(line => (Line: line, Error: ValidateLine(header, line)))
            .Where(x => x.Error is not null)
            .ToList();

        if (checkErrors.Count > 0)
        {
            var results = checkErrors
                .Select(x => new PoInvoiceLineResult(x.Line.RecordId, x.Line.PoItem, StatusError, null, null, null, null, x.Error))
                .ToList();
            foreach (var lineResult in results)
            {
                await SaveLineResultAsync(lineResult);
            }

            var message = "Not sent to SAP: " + string.Join(" ", checkErrors.Select(x => x.Error));
            await SaveHeaderResultAsync(header.RecordId, StatusError, message);
            logger.LogWarning("PO Invoice header record_id {RecordId} not sent: {Message}", header.RecordId, message);
            return new PoInvoiceCreateResult(header.RecordId, header.PoNumber, StatusError, false, Truncate(message), results);
        }

        var isTestRun = IsTestRun(header);
        var lineResults = new List<PoInvoiceLineResult>();

        foreach (var itemLines in GroupByPoItem(lines))
        {
            var first = itemLines[0];
            PoInvoiceLineResult itemResult;
            try
            {
                var request = BuildRequest(header, itemLines);
                itemResult = await SendToSapAsync(first, request, isTestRun, CancellationToken.None);
            }
            catch (Exception ex)
            {
                var sapCheck = $"ML81N / ME23N, PO {header.PoNumber} item {first.PoItem}";
                var message = ex.ToSapCreateFailureMessage("entry sheet and invoice", sapCheck);
                logger.LogError(ex, "PO Invoice failed for header record_id {RecordId}, PO {PoNumber} item {PoItem}: {Message}",
                    header.RecordId, header.PoNumber, first.PoItem, message);
                foreach (var line in itemLines)
                {
                    await SaveLineResultAsync(new PoInvoiceLineResult(line.RecordId, line.PoItem, StatusError, null, null, null, null, message));
                }

                await SaveHeaderResultAsync(header.RecordId, StatusError, $"PO {header.PoNumber} item {first.PoItem}: {message}");
                throw;
            }

            foreach (var line in itemLines)
            {
                var lineResult = itemResult with { RecordId = line.RecordId };
                await SaveLineResultAsync(lineResult);
                lineResults.Add(lineResult);
            }

            logger.LogInformation(
                "PO Invoice PO {PoNumber} item {PoItem} ({LineCount} service line(s)): Status={Status}, SheetNo={SheetNo}, InvDocNo={InvDocNo}.",
                header.PoNumber, first.PoItem, itemLines.Count, itemResult.Status, itemResult.SheetNo, itemResult.InvDocNo);

            if (itemResult.Status is StatusError or StatusNoInvoice)
            {
                break;
            }
        }

        var headerStatus = ResolveHeaderStatus(lineResults, isTestRun);
        var headerMessage = lineResults
            .Where(r => r.Status is StatusError or StatusNoInvoice)
            .Select(r => $"PO {header.PoNumber} item {r.PoItem}: {r.Message}")
            .FirstOrDefault();

        await SaveHeaderResultAsync(header.RecordId, headerStatus, headerMessage);

        return new PoInvoiceCreateResult(
            header.RecordId,
            header.PoNumber,
            headerStatus,
            headerStatus is StatusSuccess or StatusTestRun,
            Truncate(headerMessage),
            lineResults);
    }

    public static string ResolveHeaderStatus(IReadOnlyList<PoInvoiceLineResult> lineResults, bool isTestRun)
    {
        if (lineResults.Any(r => r.Status == StatusError))
        {
            return StatusError;
        }

        if (lineResults.Any(r => r.Status == StatusNoInvoice))
        {
            return StatusNoInvoice;
        }

        return isTestRun ? StatusTestRun : StatusSuccess;
    }

    public static bool IsTestRun(PoInvoiceHeader header) =>
        string.Equals(header.TestRun?.Trim(), "X", StringComparison.OrdinalIgnoreCase);

    public static string? ValidateLine(PoInvoiceHeader header, PoInvoiceLine line)
    {
        var item = string.IsNullOrWhiteSpace(line.PoItem) ? $"line record_id {line.RecordId}" : $"item {line.PoItem.Trim()}";

        if (string.IsNullOrWhiteSpace(header.PoNumber))
        {
            return $"{item}: the SAP PO number (po_number) is missing.";
        }

        if (header.PoNumber.Trim().Length > 10)
        {
            return $"{item}: the SAP PO number '{header.PoNumber.Trim()}' is longer than 10 characters.";
        }

        if (string.IsNullOrWhiteSpace(line.PoItem))
        {
            return $"{item}: the PO item (po_item) is missing.";
        }

        if (line.PoItem.Trim().Length > 5)
        {
            return $"{item}: the PO item is longer than 5 characters.";
        }

        if (!string.IsNullOrWhiteSpace(line.SapSheetNo))
        {
            return $"{item}: entry sheet {line.SapSheetNo.Trim()} was already posted for this line - not sent again.";
        }

        if (line.GrPrice is null)
        {
            return $"{item}: the service line amount (gr_price) is missing.";
        }

        if (Math.Round(line.GrPrice.Value, 2, MidpointRounding.AwayFromZero) <= 0)
        {
            return $"{item}: the service line amount (gr_price) must be above 0.00.";
        }

        return null;
    }

    public static List<List<PoInvoiceLine>> GroupByPoItem(IReadOnlyList<PoInvoiceLine> lines) =>
        lines
            .GroupBy(l => l.PoItem?.Trim() ?? string.Empty, StringComparer.Ordinal)
            .Select(g => g.ToList())
            .ToList();

    public static CreateServiceEntrySheetRequest BuildRequest(PoInvoiceHeader header, IReadOnlyList<PoInvoiceLine> itemLines)
    {
        var line = itemLines[0];
        var request = new CreateServiceEntrySheetRequest
        {
            PoNumber = header.PoNumber?.Trim() ?? string.Empty,
            PoItem = line.PoItem?.Trim() ?? string.Empty,
            ShortText = NullIfBlank(line.ShortText),
            Acceptance = line.Acceptance?.Trim(),
            AutoInvoice = NullIfBlank(line.AutoInvoice),
            TestRun = IsTestRun(header) ? "X" : string.Empty,
            PostDate = ToODataDate(line.PostDate),
            DocDate = ToODataDate(line.DocDate),
            RefDate = ToODataDate(line.RefDate),
            Begdate = ToODataDate(line.Begdate),
            Enddate = ToODataDate(line.Enddate),
            ExtNumber = NullIfBlank(line.ExtNumber),
            RefDocNo = NullIfBlank(line.RefDocNo),
            Location = NullIfBlank(line.Location),
            PersonInt = NullIfBlank(line.PersonInt),
            PersonExt = NullIfBlank(line.PersonExt),
            FinEntry = NullIfBlank(line.FinEntry),
            EsSrvSet = itemLines
                .Select(l => new ServiceEntryLineItem
                {
                    ShortText = NullIfBlank(l.LineShortText),
                    GrPrice = FormatAmount(l.GrPrice ?? 0m),
                })
                .ToList(),
        };

        return request;
    }

    public static string? ToODataDate(DateTime? value)
    {
        if (value is null)
        {
            return null;
        }

        var utcMidnight = new DateTimeOffset(DateTime.SpecifyKind(value.Value.Date, DateTimeKind.Unspecified), TimeSpan.Zero);
        return $"/Date({utcMidnight.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)})/";
    }

    public static string FormatAmount(decimal value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);

    public static PoInvoiceLineResult ClassifyReply(PoInvoiceLine line, CreateServiceEntrySheetResponseBody body, bool isTestRun)
    {
        var sheetNo = NullIfBlank(body.SheetNo);
        var invDocNo = NullIfBlank(body.InvDocNo);
        var invYear = NullIfBlank(body.InvYear);
        var pckgNo = NullIfBlank(body.PckgNo);
        var messages = JoinMessages(body.EsReturnSet?.Results);

        if (isTestRun)
        {
            var failed = body.EsReturnSet?.Results.Any(m => m.IsFailure) == true;
            return new PoInvoiceLineResult(line.RecordId, line.PoItem, failed ? StatusError : StatusTestRun,
                null, null, null, null, messages ?? (failed ? "Test run failed." : "Test run passed. Nothing was written in SAP."));
        }

        if (sheetNo is null)
        {
            throw new SapCreateReplyException(
                "SAP Z_MIGO_CREATE_SRV returned 201 but no SheetNo in the response body." + (messages is null ? string.Empty : " " + messages));
        }

        if (invDocNo is null && InvoiceWasExpected(line))
        {
            var message = $"Entry sheet {sheetNo} and its goods receipt were posted, but SAP posted NO invoice. "
                + "Do not resubmit: a resend creates a second entry sheet. "
                + (messages ?? "SAP sent no message.");
            return new PoInvoiceLineResult(line.RecordId, line.PoItem, StatusNoInvoice, sheetNo, null, invYear, pckgNo, message);
        }

        return new PoInvoiceLineResult(line.RecordId, line.PoItem, StatusSuccess, sheetNo, invDocNo, invYear, pckgNo, messages);
    }

    private static bool InvoiceWasExpected(PoInvoiceLine line)
    {
        if (line.Acceptance is not null && !string.Equals(line.Acceptance.Trim(), "X", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !string.Equals(line.AutoInvoice?.Trim(), "N", StringComparison.OrdinalIgnoreCase);
    }

    private static string? JoinMessages(IEnumerable<SapReturnMessage>? messages)
    {
        if (messages is null)
        {
            return null;
        }

        var texts = messages
            .Where(m => !string.IsNullOrWhiteSpace(m.Message))
            .Select(m => string.IsNullOrWhiteSpace(m.Type) ? m.Message.Trim() : $"{m.Type.Trim()}: {m.Message.Trim()}")
            .ToList();

        return texts.Count == 0 ? null : string.Join(" | ", texts);
    }

    private async Task<PoInvoiceLineResult> SendToSapAsync(
        PoInvoiceLine line, CreateServiceEntrySheetRequest request, bool isTestRun, CancellationToken cancellationToken)
    {
        var requestUri = $"/sap/opu/odata/sap/Z_MIGO_CREATE_SRV/ESHEADSet?sap-client={_options.ShkrSapClient}";

        var client = httpClientFactory.CreateClient(ShkrSapClientName);

        logger.LogInformation(
            "Calling SAP Z_MIGO_CREATE_SRV ESHEADSet for PO {PoNumber} item {PoItem} (TestRun={TestRun}).",
            request.PoNumber, request.PoItem, isTestRun);

        using var response = await client.PostAsJsonAsync(requestUri, request, RequestSerializerOptions, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var sapErrorMessage = await response.ReadSapErrorMessageAsync(cancellationToken);
            logger.LogError(
                "SAP Z_MIGO_CREATE_SRV call failed with status {StatusCode} for PO {PoNumber} item {PoItem}: {SapErrorMessage}",
                (int)response.StatusCode, request.PoNumber, request.PoItem, sapErrorMessage);
            return new PoInvoiceLineResult(line.RecordId, line.PoItem, StatusError, null, null, null, null, sapErrorMessage);
        }

        ODataEnvelope<CreateServiceEntrySheetResponseBody>? envelope;
        try
        {
            envelope = await response.Content.ReadFromJsonAsync<ODataEnvelope<CreateServiceEntrySheetResponseBody>>(cancellationToken);
        }
        catch (Exception ex)
        {
            throw new SapCreateReplyException("SAP Z_MIGO_CREATE_SRV answered with success but the response body could not be read.", ex);
        }

        if (envelope?.D is null)
        {
            throw new SapCreateReplyException("SAP Z_MIGO_CREATE_SRV returned an empty response body.");
        }

        return ClassifyReply(line, envelope.D, isTestRun);
    }

    private async Task<PoInvoiceHeader?> GetHeaderAsync(long recordId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT record_id, po_number, test_run
            FROM dbo.xx_poinvoice_hdr_stg_tbl_ob
            WHERE record_id = @RecordId AND process_status = 'N'
            """;

        await using var connection = new SqlConnection(_databaseOptions.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@RecordId", recordId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new PoInvoiceHeader
        {
            RecordId = reader.GetInt64(reader.GetOrdinal("record_id")),
            PoNumber = GetString(reader, "po_number"),
            TestRun = GetString(reader, "test_run"),
        };
    }

    private async Task<List<PoInvoiceLine>> GetLinesAsync(long hdrRecordId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT
                record_id, hdr_record_id, po_item, short_text, line_short_text, gr_price,
                post_date, doc_date, ref_date, begdate, enddate, ext_number, ref_doc_no,
                acceptance, auto_invoice, fin_entry, location, person_int, person_ext, sap_sheet_no
            FROM dbo.xx_poinvoice_line_stg_tbl_ob
            WHERE hdr_record_id = @HdrRecordId AND process_status = 'N'
            ORDER BY po_item ASC, record_id ASC
            """;

        await using var connection = new SqlConnection(_databaseOptions.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@HdrRecordId", hdrRecordId);

        var lines = new List<PoInvoiceLine>();

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add(new PoInvoiceLine
            {
                RecordId = reader.GetInt64(reader.GetOrdinal("record_id")),
                HdrRecordId = reader.GetInt64(reader.GetOrdinal("hdr_record_id")),
                PoItem = GetString(reader, "po_item"),
                ShortText = GetString(reader, "short_text"),
                LineShortText = GetString(reader, "line_short_text"),
                GrPrice = GetDecimal(reader, "gr_price"),
                PostDate = GetDate(reader, "post_date"),
                DocDate = GetDate(reader, "doc_date"),
                RefDate = GetDate(reader, "ref_date"),
                Begdate = GetDate(reader, "begdate"),
                Enddate = GetDate(reader, "enddate"),
                ExtNumber = GetString(reader, "ext_number"),
                RefDocNo = GetString(reader, "ref_doc_no"),
                Acceptance = GetString(reader, "acceptance"),
                AutoInvoice = GetString(reader, "auto_invoice"),
                FinEntry = GetString(reader, "fin_entry"),
                Location = GetString(reader, "location"),
                PersonInt = GetString(reader, "person_int"),
                PersonExt = GetString(reader, "person_ext"),
                SapSheetNo = GetString(reader, "sap_sheet_no"),
            });
        }

        return lines;
    }

    private async Task SaveLineResultAsync(PoInvoiceLineResult result)
    {
        const string sql = """
            UPDATE dbo.xx_poinvoice_line_stg_tbl_ob
            SET process_status = @ProcessStatus,
                sap_sheet_no = COALESCE(@SheetNo, sap_sheet_no),
                sap_inv_doc_no = COALESCE(@InvDocNo, sap_inv_doc_no),
                sap_inv_year = COALESCE(@InvYear, sap_inv_year),
                sap_pckg_no = COALESCE(@PckgNo, sap_pckg_no),
                error_msg = @ErrorMsg,
                last_update_date = @LastUpdateDate
            WHERE record_id = @RecordId
            """;

        await SaveWithOneRetryAsync($"line record_id {result.RecordId}", result.ToString(), async () =>
        {
            await using var connection = new SqlConnection(_databaseOptions.ConnectionString);
            await connection.OpenAsync(CancellationToken.None);
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.AddWithValue("@ProcessStatus", result.Status);
            command.Parameters.AddWithValue("@SheetNo", (object?)result.SheetNo ?? DBNull.Value);
            command.Parameters.AddWithValue("@InvDocNo", (object?)result.InvDocNo ?? DBNull.Value);
            command.Parameters.AddWithValue("@InvYear", (object?)result.InvYear ?? DBNull.Value);
            command.Parameters.AddWithValue("@PckgNo", (object?)result.PckgNo ?? DBNull.Value);
            command.Parameters.AddWithValue("@ErrorMsg", (object?)Truncate(result.Message) ?? DBNull.Value);
            command.Parameters.AddWithValue("@LastUpdateDate", DateTime.Now);
            command.Parameters.AddWithValue("@RecordId", result.RecordId);
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        });
    }

    private async Task SaveHeaderResultAsync(long hdrRecordId, string status, string? message)
    {
        const string sql = """
            UPDATE dbo.xx_poinvoice_hdr_stg_tbl_ob
            SET process_status = @ProcessStatus, error_msg = @ErrorMsg, last_update_date = @LastUpdateDate
            WHERE record_id = @RecordId
            """;

        await SaveWithOneRetryAsync($"header record_id {hdrRecordId}", $"Status={status}, Error={message}", async () =>
        {
            await using var connection = new SqlConnection(_databaseOptions.ConnectionString);
            await connection.OpenAsync(CancellationToken.None);
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.AddWithValue("@ProcessStatus", status);
            command.Parameters.AddWithValue("@ErrorMsg", (object?)Truncate(message) ?? DBNull.Value);
            command.Parameters.AddWithValue("@LastUpdateDate", DateTime.Now);
            command.Parameters.AddWithValue("@RecordId", hdrRecordId);
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        });
    }

    private async Task SaveWithOneRetryAsync(string what, string sapResult, Func<Task> save)
    {
        try
        {
            await save();
        }
        catch (Exception first)
        {
            logger.LogWarning(first, "Saving the PO Invoice result for {What} failed; trying once more.", what);
            try
            {
                await save();
            }
            catch (Exception second)
            {
                logger.LogError(second, "Saving the PO Invoice result for {What} failed again. SAP result: {SapResult}", what, sapResult);
                throw;
            }
        }
    }

    private static string? Truncate(string? value) =>
        value is { Length: > ErrorMsgMaxLength } ? value[..ErrorMsgMaxLength] : value;

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? GetString(SqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static decimal? GetDecimal(SqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetDecimal(ordinal);
    }

    private static DateTime? GetDate(SqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetDateTime(ordinal);
    }
}
