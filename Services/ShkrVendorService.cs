using System.Data;
using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using SHKRIntegration.Extensions;
using SHKRIntegration.Models;
using SHKRIntegration.Options;

namespace SHKRIntegration.Services;

public sealed class ShkrVendorService(
    IHttpClientFactory httpClientFactory,
    IOptions<ShkrSapApiOptions> shkrSapOptions,
    IOptions<ShkrVendorOptions> vendorOptions,
    IOptions<ShkrDatabaseOptions> databaseOptions,
    ILogger<ShkrVendorService> logger) : BackgroundService
{
    public const string ShkrSapClientName = "ShkrSap";

    private readonly ShkrSapApiOptions _shkrSapOptions = shkrSapOptions.Value;
    private readonly ShkrVendorOptions _vendorOptions = vendorOptions.Value;
    private readonly ShkrDatabaseOptions _databaseOptions = databaseOptions.Value;

    private static readonly JsonSerializerOptions RequestSerializerOptions = new(JsonSerializerDefaults.General)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_vendorOptions.DailyRunEnabled)
        {
            logger.LogWarning("ShkrVendorService: daily scheduled Vendor sync is OFF (Vendor:DailyRunEnabled = false) - ProcessId: {ProcessId}", Environment.ProcessId);
            return;
        }

        logger.LogInformation("ShkrVendorService started - daily run at {DailyRunTimeUtc} UTC - ProcessId: {ProcessId}", _vendorOptions.DailyRunTimeUtc, Environment.ProcessId);

        while (!stoppingToken.IsCancellationRequested)
        {
            var nextRun = DateTime.UtcNow.Date + _vendorOptions.DailyRunTimeUtc;
            if (nextRun <= DateTime.UtcNow)
            {
                nextRun = nextRun.AddDays(1);
            }

            try
            {
                await Task.Delay(nextRun - DateTime.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                logger.LogInformation("ShkrVendorService stopping - ProcessId: {ProcessId}", Environment.ProcessId);
                break;
            }

            await RunScheduledAsync(stoppingToken);
        }
    }

    private const int StaleErrorThresholdDays = 7;
    private const string SapDateFormat = "yyyyMMdd";
    public const string SchedulerRunTag = "Vendor-Scheduler";
    public const string ApiRunTag = "Vendor-API";

    private readonly SemaphoreSlim _runLock = new(1, 1);

    private async Task RunScheduledAsync(CancellationToken stoppingToken)
    {
        if (!await _runLock.WaitAsync(0, stoppingToken))
        {
            logger.LogWarning("[{RunTagName}] Daily vendor run skipped: a Vendor run is already in progress.", SchedulerRunTag);
            return;
        }

        try
        {
            using var runScope = BeginRunScope(SchedulerRunTag);

            try
            {
                var lastRunEndDateUtc = await GetLastRunEndDateAsync(stoppingToken);
                var (startDate, endDate) = ResolveSyncDateRange(_vendorOptions, DateTime.UtcNow, lastRunEndDateUtc);

                await RunAsync(
                    string.Empty, startDate.ToString(SapDateFormat), endDate.ToString(SapDateFormat),
                    (startDate, endDate), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Daily vendor staging sync run failed.");
            }
        }
        finally
        {
            _runLock.Release();
        }
    }

    public async Task<SyncResult?> RunFromApiAsync(
        string? vendorId, string startDate, string endDate, CancellationToken cancellationToken = default)
    {
        if (!await _runLock.WaitAsync(0, cancellationToken))
        {
            logger.LogWarning("[{RunTagName}] Vendor API run rejected: a Vendor run is already in progress.", ApiRunTag);
            return null;
        }

        try
        {
            using var runScope = BeginRunScope(ApiRunTag);

            try
            {
                return await RunAsync(vendorId ?? string.Empty, startDate, endDate, null, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Vendor API run failed.");
                throw;
            }
        }
        finally
        {
            _runLock.Release();
        }
    }

    private IDisposable? BeginRunScope(string runTagName)
    {
        var runId = Guid.NewGuid().ToString("N")[..4];
        return logger.BeginScope(new Dictionary<string, object>
        {
            ["RunTag"] = $"[{runTagName} {runId}] "
        });
    }

    private async Task<SyncResult> RunAsync(
        string vendorId, string startDate, string endDate,
        (DateTime StartDate, DateTime EndDate)? runRecordRange, CancellationToken cancellationToken)
    {
        logger.LogInformation(
            "Vendor run starting: VendorID='{VendorId}', Start_Date={StartDate}, End_Date={EndDate}.",
            vendorId, startDate, endDate);

        var allVendors = await GetAllVendors(startDate, endDate, vendorId, cancellationToken);
        var vendors = allVendors.VendorDetailsSet.Results
            .OrderBy(v => NumericKey(v.VendorId))
            .ThenBy(v => v.VendorId, StringComparer.Ordinal)
            .ThenBy(v => v.PartnerType ?? string.Empty, StringComparer.Ordinal)
            .ToList();

        var errors = new List<string>();
        var processed = 0;

        foreach (var detail in vendors)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!long.TryParse(detail.VendorId, out var numericVendorId))
            {
                logger.LogWarning("Vendor {VendorId}: VendorID is not numeric, skipped.", detail.VendorId);
                errors.Add($"Vendor {detail.VendorId}: VendorID is not numeric, skipped.");
                continue;
            }

            try
            {
                await SaveVendor(numericVendorId, detail, cancellationToken);
                processed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Vendor sync failed for VendorID {VendorId}.", detail.VendorId);
                errors.Add($"Vendor {detail.VendorId}: {ex.Message}");
            }
        }

        logger.LogInformation(
            "Vendor staging completed: {Fetched} fetched, {Processed} processed, {Failed} failed.",
            vendors.Count, processed, errors.Count);

        if (runRecordRange is { } range)
        {
            await InsertRunRecordAsync(range.StartDate, range.EndDate, cancellationToken);
        }

        await using (var storedProcedureConnection = new SqlConnection(_databaseOptions.ConnectionString))
        {
            await storedProcedureConnection.OpenAsync(cancellationToken);

            await using var promotionCommand = new SqlCommand("dbo.SHK_INT_VENDOR_IB_PRC", storedProcedureConnection)
            {
                CommandType = CommandType.StoredProcedure
            };

            await promotionCommand.ExecuteNonQueryAsync(cancellationToken);
            logger.LogInformation("SHK_INT_VENDOR_IB_PRC executed.");
        }

        await LogStaleStagingErrorsAsync(cancellationToken);

        return new SyncResult(vendors.Count, processed, errors.Count, errors);
    }

    public static (DateTime StartDate, DateTime EndDate) ResolveSyncDateRange(
        ShkrVendorOptions options, DateTime utcNow, DateTime? lastRunEndDateUtc)
    {
        var endDate = utcNow.Date;
        var startDate = lastRunEndDateUtc?.Date ?? endDate.AddDays(-options.InitialLookbackDays);

        return (startDate, endDate);
    }

    public async Task<DateTime?> GetLastRunEndDateAsync(CancellationToken cancellationToken = default)
    {
        const string sql = "SELECT TOP 1 RunEndDate FROM dbo.xx_vendor_sync_run_tbl_ib ORDER BY Id DESC";

        await using var connection = new SqlConnection(_databaseOptions.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result as DateTime?;
    }

    public async Task InsertRunRecordAsync(DateTime runStartDate, DateTime runEndDate, CancellationToken cancellationToken = default)
    {
        const string sql = """
            INSERT INTO dbo.xx_vendor_sync_run_tbl_ib (RunStartDate, RunEndDate, CreatedDate)
            VALUES (@RunStartDate, @RunEndDate, @CreatedDate)
            """;

        await using var connection = new SqlConnection(_databaseOptions.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@RunStartDate", runStartDate);
        command.Parameters.AddWithValue("@RunEndDate", runEndDate);
        command.Parameters.AddWithValue("@CreatedDate", DateTime.Now);

        await command.ExecuteNonQueryAsync(cancellationToken);
        logger.LogInformation("Vendor sync watermark advanced to {RunEndDate:yyyy-MM-dd}.", runEndDate);
    }

    public async Task<IReadOnlyList<long>> LogStaleStagingErrorsAsync(CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT VendorID FROM dbo.xx_vendor_stg_tbl_ib
            WHERE ProcessStatus = 'E' AND LastUpdateDate <= @Threshold
            """;

        await using var connection = new SqlConnection(_databaseOptions.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@Threshold", DateTime.Now.AddDays(-StaleErrorThresholdDays));

        var staleVendorIds = new List<long>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                staleVendorIds.Add(reader.GetInt64(0));
            }
        }

        if (staleVendorIds.Count > 0)
        {
            logger.LogWarning(
                "{Count} vendor(s) have been stuck in ProcessStatus='E' in xx_vendor_stg_tbl_ib for " +
                "{ThresholdDays}+ days: {VendorIds}",
                staleVendorIds.Count, StaleErrorThresholdDays, string.Join(", ", staleVendorIds));
        }

        return staleVendorIds;
    }

    public async Task<VendorHeaderData> GetAllVendors(
        string startDate, string endDate, string vendorId = "", CancellationToken cancellationToken = default)
    {
        var requestUri = $"/sap/opu/odata/SAP/Z_VEND_DETAILS_SRV/HEADERSet?sap-client={_shkrSapOptions.ShkrSapClient}";

        var requestBody = new
        {
            VendorID = vendorId,
            PartnerType = string.Empty,
            Start_Date = startDate,
            End_Date = endDate,
            VendorDetailsSet = new object[]
            {
                new
                {
                    VendorID = string.Empty,
                    VendorCode = string.Empty,
                    VendorName = string.Empty,
                    VendorType = string.Empty,
                    Country = string.Empty,
                    City = string.Empty,
                    POBox = string.Empty,
                    PostalCode = string.Empty,
                    AddressLine1 = string.Empty,
                    AddressLine2 = string.Empty,
                    Street = string.Empty,
                    Telephone1 = string.Empty,
                    Telephone2 = string.Empty,
                    Fax = string.Empty,
                    EmailAddress = string.Empty,
                    ActiveFlag = string.Empty,
                    PartnerType = string.Empty,
                    VendorAddressSet = Array.Empty<object>(),
                    VendorContactSet = Array.Empty<object>(),
                    VendorCompanySet = Array.Empty<object>()
                }
            }
        };

        var client = httpClientFactory.CreateClient(ShkrSapClientName);

        using var response = await client.PostAsJsonAsync(requestUri, requestBody, RequestSerializerOptions, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var sapErrorMessage = await response.ReadSapErrorMessageAsync(cancellationToken);
            logger.LogError(
                "SAP Vendor Details call failed with status {StatusCode}: {SapErrorMessage}",
                (int)response.StatusCode, sapErrorMessage);
            throw new HttpRequestException(
                $"SAP Vendor Details call failed with status {(int)response.StatusCode} ({response.StatusCode}): {sapErrorMessage}");
        }

        var envelope = await response.Content.ReadFromJsonAsync<ODataEnvelope<VendorHeaderData>>(cancellationToken)
            ?? throw new InvalidOperationException("SAP Vendor Details returned an empty response body.");

        return envelope.D;
    }

    public async Task SaveVendor(long vendorId, VendorDetail detail, CancellationToken cancellationToken = default)
    {
        var now = DateTime.Now;
        var partnerType = detail.PartnerType ?? string.Empty;

        await using var connection = new SqlConnection(_databaseOptions.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);

        try
        {
            await SaveVendorDetails(connection, transaction, vendorId, partnerType, [detail], now, cancellationToken);
            var addresses = detail.VendorAddressSet.Results
                .OrderBy(a => NumericKey(a.AddressId))
                .ThenBy(a => a.AddressId, StringComparer.Ordinal)
                .ToList();
            var contacts = detail.VendorContactSet.Results
                .OrderBy(c => NumericKey(c.ContactId))
                .ThenBy(c => c.ContactId, StringComparer.Ordinal)
                .ToList();
            var companies = detail.VendorCompanySet.Results
                .OrderBy(c => c.CompanyCode, StringComparer.Ordinal)
                .ThenBy(c => c.ActiveFlag, StringComparer.Ordinal)
                .ToList();

            await SaveVendorAddresses(connection, transaction, vendorId, partnerType, addresses, now, cancellationToken);
            await SaveVendorContacts(connection, transaction, vendorId, partnerType, contacts, now, cancellationToken);
            await SaveVendorCompanies(connection, transaction, vendorId, partnerType, companies, now, cancellationToken);

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private static async Task SaveVendorDetails(
        SqlConnection connection, SqlTransaction transaction, long vendorId, string partnerType,
        IReadOnlyList<VendorDetail> details, DateTime now, CancellationToken cancellationToken)
    {
        const string existsSql = "SELECT COUNT(1) FROM dbo.xx_vendor_stg_tbl_ib WHERE VendorID = @VendorID AND PartnerType = @PartnerType";

        const string updateSql = """
            UPDATE dbo.xx_vendor_stg_tbl_ib
            SET VendorCode = @VendorCode, VendorName = @VendorName, VendorType = @VendorType, Country = @Country,
                City = @City, POBox = @POBox, PostalCode = @PostalCode, AddressLine1 = @AddressLine1,
                AddressLine2 = @AddressLine2, Street = @Street, Telephone1 = @Telephone1, Telephone2 = @Telephone2,
                Fax = @Fax, EmailAddress = @EmailAddress, ActiveFlag = @ActiveFlag,
                OperationFlag = @OperationFlag, ProcessStatus = @ProcessStatus, ProcessError = NULL,
                LastUpdateDate = @LastUpdateDate
            WHERE VendorID = @VendorID AND PartnerType = @PartnerType
            """;

        const string insertSql = """
            INSERT INTO dbo.xx_vendor_stg_tbl_ib
                (VendorID, PartnerType, VendorCode, VendorName, VendorType, Country, City, POBox, PostalCode,
                 AddressLine1, AddressLine2, Street, Telephone1, Telephone2, Fax, EmailAddress, ActiveFlag,
                 OperationFlag, ProcessStatus, CreatedDate, LastUpdateDate)
            VALUES
                (@VendorID, @PartnerType, @VendorCode, @VendorName, @VendorType, @Country, @City, @POBox, @PostalCode,
                 @AddressLine1, @AddressLine2, @Street, @Telephone1, @Telephone2, @Fax, @EmailAddress, @ActiveFlag,
                 @OperationFlag, @ProcessStatus, @CreatedDate, @LastUpdateDate)
            """;

        foreach (var detail in details)
        {
            var exists = await RowExists(connection, transaction, existsSql, cancellationToken,
                ("@VendorID", vendorId), ("@PartnerType", partnerType));

            await using var command = new SqlCommand(exists ? updateSql : insertSql, connection, transaction);
            command.Parameters.AddWithValue("@VendorID", vendorId);
            command.Parameters.AddWithValue("@PartnerType", partnerType);
            command.Parameters.AddWithValue("@VendorCode", detail.VendorCode);
            command.Parameters.AddWithValue("@VendorName", detail.VendorName);
            command.Parameters.AddWithValue("@VendorType", detail.VendorType);
            command.Parameters.AddWithValue("@Country", detail.Country);
            command.Parameters.AddWithValue("@City", detail.City);
            command.Parameters.AddWithValue("@POBox", detail.PoBox);
            command.Parameters.AddWithValue("@PostalCode", detail.PostalCode);
            command.Parameters.AddWithValue("@AddressLine1", detail.AddressLine1);
            command.Parameters.AddWithValue("@AddressLine2", detail.AddressLine2);
            command.Parameters.AddWithValue("@Street", detail.Street);
            command.Parameters.AddWithValue("@Telephone1", detail.Telephone1);
            command.Parameters.AddWithValue("@Telephone2", detail.Telephone2);
            command.Parameters.AddWithValue("@Fax", detail.Fax);
            command.Parameters.AddWithValue("@EmailAddress", detail.EmailAddress);
            command.Parameters.AddWithValue("@ActiveFlag", detail.ActiveFlag);
            AddTrackingParameters(command, now);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private async Task SaveVendorAddresses(
        SqlConnection connection, SqlTransaction transaction, long vendorId, string partnerType,
        IReadOnlyList<VendorAddress> addresses, DateTime now, CancellationToken cancellationToken)
    {
        const string existsSql = """
            SELECT COUNT(1) FROM dbo.xx_vendor_address_stg_tbl_ib WHERE VendorID = @VendorID AND PartnerType = @PartnerType AND AddressId = @AddressId
            """;

        const string updateSql = """
            UPDATE dbo.xx_vendor_address_stg_tbl_ib
            SET AddressLine1 = @AddressLine1, AddressLine2 = @AddressLine2, Street = @Street, City = @City,
                POBox = @POBox, PostalCode = @PostalCode, Country = @Country, ActiveFlag = @ActiveFlag,
                OperationFlag = @OperationFlag, ProcessStatus = @ProcessStatus, ProcessError = NULL,
                LastUpdateDate = @LastUpdateDate
            WHERE VendorID = @VendorID AND PartnerType = @PartnerType AND AddressId = @AddressId
            """;

        const string insertSql = """
            INSERT INTO dbo.xx_vendor_address_stg_tbl_ib
                (VendorID, PartnerType, AddressId, AddressLine1, AddressLine2, Street, City, POBox, PostalCode, Country, ActiveFlag,
                 OperationFlag, ProcessStatus, CreatedDate, LastUpdateDate)
            VALUES
                (@VendorID, @PartnerType, @AddressId, @AddressLine1, @AddressLine2, @Street, @City, @POBox, @PostalCode, @Country, @ActiveFlag,
                 @OperationFlag, @ProcessStatus, @CreatedDate, @LastUpdateDate)
            """;

        foreach (var address in addresses)
        {
            if (!long.TryParse(address.AddressId, out var addressId))
            {
                logger.LogWarning(
                    "Vendor {VendorId}: skipping address with non-numeric AddressId {AddressId}.",
                    vendorId, address.AddressId);
                continue;
            }

            var exists = await RowExists(connection, transaction, existsSql, cancellationToken,
                ("@VendorID", vendorId), ("@PartnerType", partnerType), ("@AddressId", addressId));

            await using var command = new SqlCommand(exists ? updateSql : insertSql, connection, transaction);
            command.Parameters.AddWithValue("@VendorID", vendorId);
            command.Parameters.AddWithValue("@PartnerType", partnerType);
            command.Parameters.AddWithValue("@AddressId", addressId);
            command.Parameters.AddWithValue("@AddressLine1", address.AddressLine1);
            command.Parameters.AddWithValue("@AddressLine2", address.AddressLine2);
            command.Parameters.AddWithValue("@Street", address.Street);
            command.Parameters.AddWithValue("@City", address.City);
            command.Parameters.AddWithValue("@POBox", address.PoBox);
            command.Parameters.AddWithValue("@PostalCode", address.PostalCode);
            command.Parameters.AddWithValue("@Country", address.Country);
            command.Parameters.AddWithValue("@ActiveFlag", address.ActiveFlag);
            AddTrackingParameters(command, now);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private async Task SaveVendorContacts(
        SqlConnection connection, SqlTransaction transaction, long vendorId, string partnerType,
        IReadOnlyList<VendorContact> contacts, DateTime now, CancellationToken cancellationToken)
    {
        const string existsSql = """
            SELECT COUNT(1) FROM dbo.xx_vendor_contacts_stg_tbl_ib WHERE VendorID = @VendorID AND PartnerType = @PartnerType AND ContactId = @ContactId
            """;

        const string updateSql = """
            UPDATE dbo.xx_vendor_contacts_stg_tbl_ib
            SET FirstName = @FirstName, LastName = @LastName, Title = @Title, Telephone1 = @Telephone1,
                Telephone2 = @Telephone2, Fax = @Fax, EmailAddress = @EmailAddress, ActiveFlag = @ActiveFlag,
                OperationFlag = @OperationFlag, ProcessStatus = @ProcessStatus, ProcessError = NULL,
                LastUpdateDate = @LastUpdateDate
            WHERE VendorID = @VendorID AND PartnerType = @PartnerType AND ContactId = @ContactId
            """;

        const string insertSql = """
            INSERT INTO dbo.xx_vendor_contacts_stg_tbl_ib
                (VendorID, PartnerType, ContactId, FirstName, LastName, Title, Telephone1, Telephone2, Fax, EmailAddress, ActiveFlag,
                 OperationFlag, ProcessStatus, CreatedDate, LastUpdateDate)
            VALUES
                (@VendorID, @PartnerType, @ContactId, @FirstName, @LastName, @Title, @Telephone1, @Telephone2, @Fax, @EmailAddress, @ActiveFlag,
                 @OperationFlag, @ProcessStatus, @CreatedDate, @LastUpdateDate)
            """;

        foreach (var contact in contacts)
        {
            if (!long.TryParse(contact.ContactId, out var contactId))
            {
                logger.LogWarning(
                    "Vendor {VendorId}: skipping contact with non-numeric ContactId {ContactId}.",
                    vendorId, contact.ContactId);
                continue;
            }

            var exists = await RowExists(connection, transaction, existsSql, cancellationToken,
                ("@VendorID", vendorId), ("@PartnerType", partnerType), ("@ContactId", contactId));

            await using var command = new SqlCommand(exists ? updateSql : insertSql, connection, transaction);
            command.Parameters.AddWithValue("@VendorID", vendorId);
            command.Parameters.AddWithValue("@PartnerType", partnerType);
            command.Parameters.AddWithValue("@ContactId", contactId);
            command.Parameters.AddWithValue("@FirstName", contact.FirstName);
            command.Parameters.AddWithValue("@LastName", contact.LastName);
            command.Parameters.AddWithValue("@Title", contact.Title);
            command.Parameters.AddWithValue("@Telephone1", contact.Telephone1);
            command.Parameters.AddWithValue("@Telephone2", contact.Telephone2);
            command.Parameters.AddWithValue("@Fax", contact.Fax);
            command.Parameters.AddWithValue("@EmailAddress", contact.EmailAddress);
            command.Parameters.AddWithValue("@ActiveFlag", contact.ActiveFlag);
            AddTrackingParameters(command, now);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task SaveVendorCompanies(
        SqlConnection connection, SqlTransaction transaction, long vendorId, string partnerType,
        IReadOnlyList<VendorCompany> companies, DateTime now, CancellationToken cancellationToken)
    {
        const string existsSql = """
            SELECT COUNT(1) FROM dbo.xx_vendor_company_map_stg_tbl_ib
            WHERE VendorID = @VendorID AND PartnerType = @PartnerType AND CompanyCode = @CompanyCode AND ActiveFlag = @ActiveFlag
            """;

        const string updateSql = """
            UPDATE dbo.xx_vendor_company_map_stg_tbl_ib
            SET PaymentTerms = @PaymentTerms,
                OperationFlag = @OperationFlag, ProcessStatus = @ProcessStatus, ProcessError = NULL,
                LastUpdateDate = @LastUpdateDate
            WHERE VendorID = @VendorID AND PartnerType = @PartnerType AND CompanyCode = @CompanyCode AND ActiveFlag = @ActiveFlag
            """;

        const string insertSql = """
            INSERT INTO dbo.xx_vendor_company_map_stg_tbl_ib
                (VendorID, PartnerType, CompanyCode, ActiveFlag, PaymentTerms,
                 OperationFlag, ProcessStatus, CreatedDate, LastUpdateDate)
            VALUES
                (@VendorID, @PartnerType, @CompanyCode, @ActiveFlag, @PaymentTerms,
                 @OperationFlag, @ProcessStatus, @CreatedDate, @LastUpdateDate)
            """;

        foreach (var company in companies)
        {
            var exists = await RowExists(connection, transaction, existsSql, cancellationToken,
                ("@VendorID", vendorId), ("@PartnerType", partnerType), ("@CompanyCode", company.CompanyCode), ("@ActiveFlag", company.ActiveFlag));

            await using var command = new SqlCommand(exists ? updateSql : insertSql, connection, transaction);
            command.Parameters.AddWithValue("@VendorID", vendorId);
            command.Parameters.AddWithValue("@PartnerType", partnerType);
            command.Parameters.AddWithValue("@CompanyCode", company.CompanyCode);
            command.Parameters.AddWithValue("@ActiveFlag", company.ActiveFlag);
            command.Parameters.AddWithValue("@PaymentTerms", DBNull.Value);
            AddTrackingParameters(command, now);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static long NumericKey(string? value) =>
        long.TryParse(value, out var number) ? number : long.MaxValue;

    private static void AddTrackingParameters(SqlCommand command, DateTime now)
    {
        command.Parameters.AddWithValue("@OperationFlag", "I");
        command.Parameters.AddWithValue("@ProcessStatus", "N");
        command.Parameters.AddWithValue("@CreatedDate", now);
        command.Parameters.AddWithValue("@LastUpdateDate", now);
    }

    private static async Task<bool> RowExists(
        SqlConnection connection, SqlTransaction transaction, string existsSql, CancellationToken cancellationToken,
        params (string Name, object Value)[] keyParameters)
    {
        await using var command = new SqlCommand(existsSql, connection, transaction);
        foreach (var (name, value) in keyParameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var count = (int)(await command.ExecuteScalarAsync(cancellationToken))!;
        return count > 0;
    }
}
