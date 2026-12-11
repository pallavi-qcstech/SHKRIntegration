using Microsoft.AspNetCore.Mvc;
using SHKRIntegration.Services;

namespace SHKRIntegration.Controllers;

[ApiController]
[Route("SHKRIntegration/api/Outbound")]
// public sealed class PoInvoiceController(ShkrPoInvoiceService poInvoiceService) : ControllerBase
public sealed class PoInvoiceController : ControllerBase
{
    // [HttpPost("poinvoice")]
    // public async Task<IActionResult> Create([FromQuery] long recordId, CancellationToken cancellationToken)
    // {
    //     var result = await poInvoiceService.CreateAsync(recordId, cancellationToken);
    //     return Ok(result);
    // }
}
