using KorridorX.Configuration;
using KorridorX.Data;
using KorridorX.Infrastructure;
using KorridorX.Services.Treasury;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace KorridorX.Controllers;

[ApiController]
[Authorize(Roles = "Admin,SuperAdmin,Operations")]
[EnableRateLimiting(SecurityRateLimitPolicies.Sensitive)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/admin/treasury/send-liquidity")]
public sealed class AdminSendLiquidityPreviewController(AppDbContext db) : ControllerBase
{
    [HttpGet("transfers")]
    public async Task<IActionResult> List([FromQuery] int page = 1, [FromQuery] int pageSize = 20,
        CancellationToken ct = default)
    {
        if (page is < 1 or > 100000 || pageSize is < 1 or > 50)
            return BadRequest(ApiResponses.Fail("Page must be between 1 and 100000; page size between 1 and 50."));
        var result = await HouseSendReconciliationReadService.ListAsync(db, page, pageSize, ct);
        return Ok(ApiResponses.OkPaged(result.Items, result.Meta, "Read-only house Send inventory."));
    }

    [HttpGet("transfers/{transferId:guid}/reconciliation")]
    public async Task<IActionResult> Reconciliation(Guid transferId, CancellationToken ct)
    {
        var result = await HouseSendReconciliationReadService.ReadAsync(db, transferId, ct);
        if (result is null) return NotFound(ApiResponses.Fail("Transfer not found.", "NOT_FOUND"));
        return Ok(ApiResponses.Ok(result, "Read-only reconciliation evidence; provider costs and cash returns are not verified."));
    }

    [HttpGet("transfers/{transferId:guid}/accounting-exposure")]
    public async Task<IActionResult> AccountingExposure(Guid transferId, CancellationToken ct)
    {
        var result = await HouseSendAccountingExposureService.ReadAsync(db, transferId, ct);
        if (result is null) return NotFound(ApiResponses.Fail("Transfer not found.", "NOT_FOUND"));
        return Ok(ApiResponses.Ok(result, "Read-only house exposure; not payout authorization or verified realized profit."));
    }

    [HttpGet("transfers/{transferId:guid}/preview")]
    public async Task<IActionResult> Preview(Guid transferId, [FromQuery] decimal? estimatedAdditionalCost,
        [FromQuery] decimal? minimumBenefit, CancellationToken ct)
    {
        if (!estimatedAdditionalCost.HasValue || estimatedAdditionalCost.Value < 0m ||
            !minimumBenefit.HasValue || minimumBenefit.Value <= 0m)
            return BadRequest(ApiResponses.Fail("Provide estimated additional cost (zero or greater) and minimum benefit (positive) in destination currency."));
        var result = await SendLiquidityPreviewService.PreviewAsync(db, transferId,
            estimatedAdditionalCost.Value, minimumBenefit.Value, ct);
        if (result is null) return NotFound(ApiResponses.Fail("Transfer not found.", "NOT_FOUND"));
        return Ok(ApiResponses.Ok(result, "Indicative assessment only. No funds moved and provider liquidity has not been verified."));
    }
}
