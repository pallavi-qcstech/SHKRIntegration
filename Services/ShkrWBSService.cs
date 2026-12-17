using System.Data;
using System.Globalization;
using System.Net.Http.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using SHKRIntegration.Extensions;
using SHKRIntegration.Models;
using SHKRIntegration.Options;
using SHKRIntegration.Services.SapDataSync;

namespace SHKRIntegration.Services;

public sealed class ShkrWBSService(
    IHttpClientFactory httpClientFactory,
    IOptions<ShkrSapApiOptions> shkrSapOptions,
    IOptions<ShkrDatabaseOptions> databaseOptions,
    ILogger<ShkrWBSService> logger)
{
    public const string ProcedureName = "dbo.SHK_INT_SAPCOSTCODE_IB_PRC";

    private readonly ShkrSapApiOptions _options = shkrSapOptions.Value;
    private readonly ShkrDatabaseOptions _databaseOptions = databaseOptions.Value;

    public async Task<List<WbsHierarchy>> GetWbsHierarchyAsync(
        // string projectCode,
        DateTime lastUpdateFrom, CancellationToken cancellationToken = default)
    {
        var client = httpClientFactory.CreateClient(ShkrProjectService.ShkrSapClientName);
        // var requestUri =
        //     $"/sap/opu/odata/SAP/ZPS_PROJ_SRV/hierarchySet?sap-client={_options.ShkrSapClient}&$filter=PROJECTCODE eq '{projectCode}'";
        var requestUri =
            $"/sap/opu/odata/SAP/ZPS_PROJ_SRV/hierarchySet?sap-client={_options.ShkrSapClient}&$filter=CREATEDON ge '{lastUpdateFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}'";

        using var response = await client.GetAsync(requestUri, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var sapErrorMessage = await response.ReadSapErrorMessageAsync(cancellationToken);
            logger.LogError(
                "SAP hierarchySet call to {RequestUri} failed with status {StatusCode}: {SapErrorMessage}",
                requestUri, (int)response.StatusCode, sapErrorMessage);
            throw new HttpRequestException(
                $"SAP call to {requestUri} failed with status {(int)response.StatusCode} ({response.StatusCode}): {sapErrorMessage}");
        }

        var envelope = await response.Content.ReadFromJsonAsync<ODataEnvelope<ODataResultSet<WbsHierarchy>>>(cancellationToken)
            ?? throw new InvalidOperationException($"SAP call to {requestUri} returned an empty response body.");

        return envelope.D.Results;
    }

    public async Task<long> SaveWbs(WbsHierarchy wbs, DateTime filterDate, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_databaseOptions.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        const string latestSql = """
            SELECT TOP (1) record_id, process_status, process_status_wbs
            FROM dbo.xx_sap_costcode_stg_tbl_ib
            WHERE project_code = @ProjectCode AND sap_wbs = @SapWbs AND ISNULL(parent_wbs, '') = ISNULL(@ParentWbs, '')
            ORDER BY record_id DESC
            """;

        const string updateSql = """
            UPDATE dbo.xx_sap_costcode_stg_tbl_ib
            SET project_name = @ProjectName, sap_wbs_name = @SapWbsName, parent_wbs = @ParentWbs,
                wbs_type = @WbsType, sap_stripped_wbs = @SapStrippedWbs, plant = @Plant,
                con_key = @ConKey, func_area = @FuncArea, sap_createdon = @SapCreatedOn,
                operation_flag = @OperationFlag, process_status = @ProcessStatus, error_msg = NULL,
                process_status_wbs = CASE WHEN process_status_wbs = 'S' THEN process_status_wbs ELSE @ProcessStatusWbs END,
                error_msg_wbs = CASE WHEN process_status_wbs = 'S' THEN error_msg_wbs ELSE NULL END,
                pmweb_wbs_id = CASE WHEN process_status_wbs = 'S' THEN pmweb_wbs_id ELSE NULL END,
                pmweb_wbs_config_id = CASE WHEN process_status_wbs = 'S' THEN pmweb_wbs_config_id ELSE NULL END,
                creation_date = @CreationDate, last_update_date = @LastUpdateDate
            WHERE record_id = @RecordId
            """;

        const string insertSql = """
            INSERT INTO dbo.xx_sap_costcode_stg_tbl_ib
                (project_code, project_name, sap_wbs, sap_wbs_name, parent_wbs, wbs_type,
                 sap_stripped_wbs, plant, con_key, func_area, sap_createdon, operation_flag,
                 process_status, process_status_wbs, creation_date, last_update_date)
            VALUES
                (@ProjectCode, @ProjectName, @SapWbs, @SapWbsName, @ParentWbs, @WbsType,
                 @SapStrippedWbs, @Plant, @ConKey, @FuncArea, @SapCreatedOn, @OperationFlag,
                 @ProcessStatus, @ProcessStatusWbs, @CreationDate, @LastUpdateDate);
            SELECT CAST(SCOPE_IDENTITY() AS bigint);
            """;

        long? waitingRecordId = null;
        await using (var latestCmd = new SqlCommand(latestSql, connection))
        {
            latestCmd.Parameters.AddWithValue("@ProjectCode", wbs.ProjectCode);
            latestCmd.Parameters.AddWithValue("@SapWbs", wbs.Wbs);
            latestCmd.Parameters.AddWithValue("@ParentWbs", string.IsNullOrEmpty(wbs.UpWbs) ? DBNull.Value : wbs.UpWbs);
            await using var reader = await latestCmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                var status = reader.IsDBNull(1) ? null : reader.GetString(1).Trim();
                var statusWbs = reader.IsDBNull(2) ? null : reader.GetString(2).Trim();
                if (status == "N" || statusWbs == "N")
                {
                    waitingRecordId = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
                }
            }
        }

        await using var command = new SqlCommand(waitingRecordId is null ? insertSql : updateSql, connection);
        if (waitingRecordId is not null)
        {
            command.Parameters.AddWithValue("@RecordId", waitingRecordId.Value);
        }

        command.Parameters.AddWithValue("@ProjectCode", wbs.ProjectCode);
        command.Parameters.AddWithValue("@ProjectName", wbs.ProjectName);
        command.Parameters.AddWithValue("@SapWbs", wbs.Wbs);
        command.Parameters.AddWithValue("@SapWbsName", wbs.Name);
        command.Parameters.AddWithValue("@ParentWbs", string.IsNullOrEmpty(wbs.UpWbs) ? DBNull.Value : wbs.UpWbs);

        command.Parameters.AddWithValue("@WbsType", wbs.Detail);

        command.Parameters.AddWithValue("@SapStrippedWbs", ComputeSapStrippedWbs(wbs));

        command.Parameters.AddWithValue("@Plant", string.IsNullOrEmpty(wbs.Plant) ? DBNull.Value : wbs.Plant);
        command.Parameters.AddWithValue("@ConKey", string.IsNullOrEmpty(wbs.ConKey) ? DBNull.Value : wbs.ConKey);
        command.Parameters.AddWithValue("@FuncArea", string.IsNullOrEmpty(wbs.FuncArea) ? DBNull.Value : wbs.FuncArea);
        command.Parameters.AddWithValue("@SapCreatedOn", string.IsNullOrEmpty(wbs.CreatedOn) ? DBNull.Value : wbs.CreatedOn);

        command.Parameters.AddWithValue("@OperationFlag", "I");
        command.Parameters.AddWithValue("@ProcessStatus", "N");
        command.Parameters.Add("@CreationDate", SqlDbType.Date).Value = filterDate.Date;
        command.Parameters.Add("@LastUpdateDate", SqlDbType.Date).Value = DateTime.Now.Date;
        command.Parameters.AddWithValue("@ProcessStatusWbs", "N");

        if (waitingRecordId is not null)
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
            return waitingRecordId.Value;
        }

        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private string ComputeSapStrippedWbs(WbsHierarchy wbs)
    {
        if (string.IsNullOrEmpty(wbs.UpWbs) ||
            !string.Equals(wbs.Detail, "WBS Element", StringComparison.OrdinalIgnoreCase))
        {
            return wbs.Wbs;
        }

        var suffixLength = wbs.Wbs.Length - wbs.UpWbs.Length;
        if (suffixLength <= 0)
        {
            logger.LogWarning(
                "WBS {Wbs} is not longer than its parent {ParentWbs}; sap_stripped_wbs staged as empty.",
                wbs.Wbs, wbs.UpWbs);
            return string.Empty;
        }

        var suffix = wbs.Wbs[^suffixLength..];
        return suffix[0] == '-' ? suffix[1..] : suffix;
    }

    public async Task RunShkrWBSAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_databaseOptions.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        await using var command = new SqlCommand("dbo.SHK_INT_SAPCOSTCODE_IB_PRC", connection)
        {
            CommandType = CommandType.StoredProcedure
        };

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<SyncResult> FetchSapDataToStagingTableAsync(
        // string projectCode,
        DateTime lastUpdateFrom, CancellationToken cancellationToken = default)
    {
        var wbsRows = await GetWbsHierarchyAsync(lastUpdateFrom, cancellationToken);

        logger.LogInformation(
            "WBS sync for projects created on or after {LastUpdateDate:yyyy-MM-dd} (SAP filter CREATEDON ge): {Count} WBS row(s) fetched, staging and promoting.",
            lastUpdateFrom, wbsRows.Count);

        var staged = 0;
        var errors = new List<string>();
        var stagedRecordIds = new List<long>();

        foreach (var wbs in wbsRows)
        {
            try
            {
                stagedRecordIds.Add(await SaveWbs(wbs, lastUpdateFrom, cancellationToken));
                staged++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "WBS sync failed to stage WBS {Wbs} for project {ProjectCode}.", wbs.Wbs, wbs.ProjectCode);
                errors.Add($"{wbs.Wbs}: {ex.Message}");
            }
        }

        var procedureResult = await ShkrSapDataSyncProcedureRunner.RunAsync(
            _databaseOptions.ConnectionString,
            ProcedureName,
            new SapDataSyncStagingRows(
                "dbo.xx_sap_costcode_stg_tbl_ib",
                "CONCAT(ISNULL(t.process_status, '-'), '/', ISNULL(t.process_status_wbs, '-'))",
                stagedRecordIds),
            logger,
            cancellationToken);

        return new SyncResult(wbsRows.Count, staged, errors.Count, errors) { StoredProcedure = procedureResult };
    }
}
