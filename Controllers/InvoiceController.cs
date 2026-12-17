using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using SHKRIntegration.Services;
using SHKRIntegration.Services.SapDataSync;

namespace SHKRIntegration.Controllers;

[ApiController]
[Route("SHKRIntegration/api/Inbound")]
public sealed class InvoiceController(ShkrInvoiceService invoiceService) : ControllerBase
{
    [HttpPost("invoice")]
    public async Task<IActionResult> Sync(
        [FromQuery] string? lastUpdateDate, CancellationToken cancellationToken)
    {
        if (!DateTime.TryParseExact(lastUpdateDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var lastUpdateFrom))
        {
            return BadRequest("lastUpdateDate is required (yyyy-MM-dd).");
        }

        using var runLock = ShkrSapDataSyncRunLock.TryAcquire("invoice");
        if (runLock is null)
        {
            return Conflict(ShkrSapDataSyncRunLock.AlreadyRunningMessage("invoice"));
        }

        var result = await invoiceService.FetchSapDataToStagingTableAsync(lastUpdateFrom, cancellationToken);
        return Ok(result);
    }
}
