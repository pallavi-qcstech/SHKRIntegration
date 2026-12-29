using System.Data;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using SHKRIntegration.Extensions;
using SHKRIntegration.Models;
using SHKRIntegration.Options;
using SHKRIntegration.Services.SapDataSync;

namespace SHKRIntegration.Services;

public sealed class ShkrMaterialService(
    IHttpClientFactory httpClientFactory,
    IOptions<ShkrSapApiOptions> shkrSapOptions,
    IOptions<ShkrDatabaseOptions> databaseOptions,
    ILogger<ShkrMaterialService> logger)
{
    public const string ShkrSapClientName = "ShkrSapMaterial";
    public const string ProcedureName = "dbo.SHK_INT_MATERIAL_PRC";
    public const string SapDateFormat = "yyyyMMdd";

    private readonly ShkrSapApiOptions _options = shkrSapOptions.Value;
    private readonly ShkrDatabaseOptions _databaseOptions = databaseOptions.Value;

    private static readonly JsonSerializerOptions RequestSerializerOptions = new(JsonSerializerDefaults.General)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private const string UpsertSql = """
        SET XACT_ABORT ON;
        BEGIN TRANSACTION;

        DECLARE @RecordId bigint, @LatestStatus varchar(1), @SameData bit = 0;

        SELECT TOP (1) @RecordId = record_id, @LatestStatus = process_status
        FROM dbo.xx_material_stg_tbl_ib WITH (UPDLOCK, HOLDLOCK)
        WHERE material_number = @MaterialNumber
        ORDER BY record_id DESC;

        IF EXISTS (
            SELECT material_name, description, company_code, material_group, material_group_descr, material_type, industry,
                   base_unit_of_measure, purchase_order_unit_of_measure, department, division, product_hierarchy, lab_office
            FROM dbo.xx_material_stg_tbl_ib WHERE record_id = @RecordId
            INTERSECT
            SELECT @MaterialName, @Description, @CompanyCode, @MaterialGroup, @MaterialGroupDescr, @MaterialType, @Industry,
                   @BaseUom, @PoUom, @Department, @Division, @ProductHierarchy, @LabOffice)
            SET @SameData = 1;

        IF @LatestStatus = 'N' OR (@LatestStatus <> 'E' AND @SameData = 1)
            UPDATE dbo.xx_material_stg_tbl_ib
            SET material_number = @MaterialNumber, material_name = @MaterialName, description = @Description,
                company_code = @CompanyCode, material_group = @MaterialGroup, material_group_descr = @MaterialGroupDescr,
                material_type = @MaterialType, industry = @Industry, base_unit_of_measure = @BaseUom,
                purchase_order_unit_of_measure = @PoUom, department = @Department, division = @Division,
                product_hierarchy = @ProductHierarchy, lab_office = @LabOffice,
                operation_flag = @OperationFlag, process_status = @ProcessStatus, error_msg = NULL,
                last_update_date = @LastUpdateDate
            WHERE record_id = @RecordId;
        ELSE
        BEGIN
            INSERT INTO dbo.xx_material_stg_tbl_ib
                (material_number, material_name, description, company_code, material_group, material_group_descr,
                 material_type, industry, base_unit_of_measure, purchase_order_unit_of_measure, department, division,
                 product_hierarchy, lab_office, operation_flag, process_status, creation_date, last_update_date)
            VALUES
                (@MaterialNumber, @MaterialName, @Description, @CompanyCode, @MaterialGroup, @MaterialGroupDescr,
                 @MaterialType, @Industry, @BaseUom, @PoUom, @Department, @Division,
                 @ProductHierarchy, @LabOffice, @OperationFlag, @ProcessStatus, @CreationDate, @LastUpdateDate);

            SET @RecordId = SCOPE_IDENTITY();
        END

        COMMIT TRANSACTION;

        SELECT @RecordId;
        """;

    public static string? ValidateSapDate(string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTime.TryParseExact(value.Trim(), SapDateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            ? null
            : $"{name} '{value}' is not a date in yyyyMMdd form (for example 20260101). SAP was not called.";
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public async Task<List<MaterialItem>> GetMaterialsAsync(
        string? materialNumber, string? startDate = null, string? endDate = null, CancellationToken cancellationToken = default)
    {
        var client = httpClientFactory.CreateClient(ShkrSapClientName);
        var requestUri =
            $"/sap/opu/odata/SAP/Z_MATERIAL_DET_SRV/HEADERSet?sap-client={_options.ShkrSapClient}&sap-language={_options.ShkrSapLanguage}";

        var requestBody = new MaterialRequest
        {
            MaterialNumber = materialNumber ?? string.Empty,
            StartDate = NullIfBlank(startDate),
            EndDate = NullIfBlank(endDate)
        };

        using var response = await client.PostAsJsonAsync(requestUri, requestBody, RequestSerializerOptions, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var sapErrorMessage = await response.ReadSapErrorMessageAsync(cancellationToken);
            logger.LogError(
                "SAP Material call to {RequestUri} failed with status {StatusCode}: {SapErrorMessage}",
                requestUri, (int)response.StatusCode, sapErrorMessage);
            throw new HttpRequestException(
                $"SAP call to {requestUri} failed with status {(int)response.StatusCode} ({response.StatusCode}): {sapErrorMessage}");
        }

        var envelope = await response.Content.ReadFromJsonAsync<ODataEnvelope<MaterialHeader>>(cancellationToken)
            ?? throw new InvalidOperationException($"SAP call to {requestUri} returned an empty response body.");

        var materials = envelope.D.ItemSet?.Results ?? [];

        logger.LogInformation(
            "SAP Material call returned HTTP {StatusCode} with {Count} material(s) (MaterialNumber='{MaterialNumber}', Start_Date='{StartDate}', End_Date='{EndDate}').",
            (int)response.StatusCode, materials.Count, requestBody.MaterialNumber, requestBody.StartDate, requestBody.EndDate);

        return materials;
    }

    public async Task<SyncResult> FetchSapDataToStagingTableAsync(
        string? materialNumber, string? startDate = null, string? endDate = null, CancellationToken cancellationToken = default)
    {
        var materials = await GetMaterialsAsync(materialNumber, startDate, endDate, cancellationToken);

        var (staged, errors, stagedRecordIds) = await StageMaterialsAsync(materials, DateTime.Now, cancellationToken);

        logger.LogInformation(
            "Material staging completed: {Fetched} fetched, {Staged} staged, {Failed} failed.",
            materials.Count, staged, errors.Count);

        var procedureResult = await ShkrSapDataSyncProcedureRunner.RunAsync(
            _databaseOptions.ConnectionString,
            ProcedureName,
            new SapDataSyncStagingRows("dbo.xx_material_stg_tbl_ib", "t.process_status", stagedRecordIds),
            logger,
            cancellationToken);

        return new SyncResult(materials.Count, staged, errors.Count, errors) { StoredProcedure = procedureResult };
    }

    public async Task<(int Staged, List<string> Errors)> SaveMaterialsAsync(
        IReadOnlyList<MaterialItem> materials, DateTime runDate, CancellationToken cancellationToken = default)
    {
        var (staged, errors, _) = await StageMaterialsAsync(materials, runDate, cancellationToken);
        return (staged, errors);
    }

    private async Task<(int Staged, List<string> Errors, List<long> RecordIds)> StageMaterialsAsync(
        IReadOnlyList<MaterialItem> materials, DateTime runDate, CancellationToken cancellationToken)
    {
        var staged = 0;
        var errors = new List<string>();
        var recordIds = new List<long>();

        if (materials.Count == 0)
        {
            return (staged, errors, recordIds);
        }

        await using var connection = new SqlConnection(_databaseOptions.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        var lastPerNumber = materials
            .Reverse()
            .DistinctBy(m => m.MaterialNumber?.TrimEnd(' '), StringComparer.OrdinalIgnoreCase)
            .Reverse()
            .ToList();

        foreach (var material in lastPerNumber)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                recordIds.Add(await SaveMaterialAsync(connection, material, runDate, cancellationToken));
                staged++;
            }
            catch (SqlException ex) when (connection.State == ConnectionState.Open)
            {
                logger.LogError(ex, "Material sync failed to stage MaterialNumber {MaterialNumber}.", material.MaterialNumber);
                errors.Add($"{material.MaterialNumber}: {ex.Message}");
            }
            catch (SqlException ex)
            {
                logger.LogError(
                    ex,
                    "Material staging stopped: database connection lost after {Staged} of {Total} material(s) staged ({Failed} failed); {ProcedureName} not run.",
                    staged, materials.Count, errors.Count, ProcedureName);
                throw;
            }
        }

        return (staged, errors, recordIds);
    }

    private static async Task<long> SaveMaterialAsync(
        SqlConnection connection, MaterialItem material, DateTime runDate, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(UpsertSql, connection);
        var parameters = command.Parameters;

        AddText(parameters, "@MaterialNumber", SqlDbType.VarChar, 40, material.MaterialNumber);
        AddText(parameters, "@MaterialName", SqlDbType.NVarChar, 240, material.MaterialName);
        AddText(parameters, "@Description", SqlDbType.NVarChar, 240, material.Description);
        AddText(parameters, "@CompanyCode", SqlDbType.VarChar, 4, material.CompanyCode);
        AddText(parameters, "@MaterialGroup", SqlDbType.VarChar, 9, material.MaterialGroup);
        AddText(parameters, "@MaterialGroupDescr", SqlDbType.NVarChar, 240, material.MaterialGroupDescr);
        AddText(parameters, "@MaterialType", SqlDbType.VarChar, 4, material.MaterialType);
        AddText(parameters, "@Industry", SqlDbType.VarChar, 1, material.Industry);
        AddText(parameters, "@BaseUom", SqlDbType.VarChar, 3, material.BaseUnitOfMeasure);
        AddText(parameters, "@PoUom", SqlDbType.VarChar, 3, material.PurchaseOrderUnitOfMeasure);
        AddText(parameters, "@Department", SqlDbType.VarChar, 3, material.Department);
        AddText(parameters, "@Division", SqlDbType.VarChar, 2, material.Division);
        AddText(parameters, "@ProductHierarchy", SqlDbType.VarChar, 18, material.ProductHierarchy);
        AddText(parameters, "@LabOffice", SqlDbType.VarChar, 3, material.LabOffice);
        AddText(parameters, "@OperationFlag", SqlDbType.VarChar, 1, "I");
        AddText(parameters, "@ProcessStatus", SqlDbType.VarChar, 1, "N");
        parameters.Add("@CreationDate", SqlDbType.DateTime2).Value = runDate;
        parameters.Add("@LastUpdateDate", SqlDbType.DateTime2).Value = runDate;

        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private static void AddText(SqlParameterCollection parameters, string name, SqlDbType type, int columnSize, string? value)
    {
        var size = value is null ? columnSize : Math.Max(columnSize, value.Length);
        parameters.Add(name, type, size).Value = value is null ? DBNull.Value : value;
    }
}
