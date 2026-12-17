using Microsoft.AspNetCore.Mvc;
using SHKRIntegration.Services;
using SHKRIntegration.Services.SapDataSync;

namespace SHKRIntegration.Controllers;

[ApiController]
[Route("SHKRIntegration/api/Inbound")]
public sealed class MaterialController(ShkrMaterialService materialService) : ControllerBase
{
    [HttpPost("material")]
    public async Task<IActionResult> Sync(
        [FromQuery] string? materialNumber,
        [FromQuery(Name = "Start_Date")] string? startDate,
        [FromQuery(Name = "End_Date")] string? endDate,
        CancellationToken cancellationToken)
    {
        var dateError = ShkrMaterialService.ValidateSapDate("Start_Date", startDate)
            ?? ShkrMaterialService.ValidateSapDate("End_Date", endDate);
        if (dateError is not null)
        {
            return BadRequest(dateError);
        }

        using var runLock = ShkrSapDataSyncRunLock.TryAcquire("material");
        if (runLock is null)
        {
            return Conflict(ShkrSapDataSyncRunLock.AlreadyRunningMessage("material"));
        }

        var result = await materialService.FetchSapDataToStagingTableAsync(materialNumber, startDate, endDate, cancellationToken);
        return Ok(result);
    }
}
