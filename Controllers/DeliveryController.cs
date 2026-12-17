using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using SHKRIntegration.Services;
using SHKRIntegration.Services.SapDataSync;

namespace SHKRIntegration.Controllers;

[ApiController]
[Route("SHKRIntegration/api/Inbound")]
public sealed class DeliveryController(ShkrDeliveryService deliveryService) : ControllerBase
{
    [HttpPost("delivery")]
    public async Task<IActionResult> Sync(
        [FromQuery] string? lastUpdateDate, CancellationToken cancellationToken)
    {
        if (!DateTime.TryParseExact(lastUpdateDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var lastUpdateFrom))
        {
            return BadRequest("lastUpdateDate is required (yyyy-MM-dd).");
        }

        using var runLock = ShkrSapDataSyncRunLock.TryAcquire("delivery");
        if (runLock is null)
        {
            return Conflict(ShkrSapDataSyncRunLock.AlreadyRunningMessage("delivery"));
        }

        var result = await deliveryService.FetchSapDataToStagingTableAsync(lastUpdateFrom, cancellationToken);
        return Ok(result);
    }
}
