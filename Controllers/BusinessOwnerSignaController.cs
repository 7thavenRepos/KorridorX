using System.Security.Claims;
using KorridorX.Configuration;
using KorridorX.Infrastructure;
using KorridorX.Services.Compliance;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace KorridorX.Controllers;

[Authorize(Roles = "Business,BusinessAdmin")]
[EnableRateLimiting(SecurityRateLimitPolicies.Sensitive)]
[ApiController]
[Route("api/business-kyb/applications/{applicationId:guid}/owners/{ownerId:guid}/signa")]
public sealed class BusinessOwnerSignaController(IBusinessOwnerSignaService service) : ControllerBase
{
    [HttpPost("request")]
    public async Task<IActionResult> RequestVerification(Guid applicationId, Guid ownerId, CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.RequestAsync(UserId(), applicationId, ownerId, ct), "Owner verification requested."));

    [HttpGet("status")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Status(Guid applicationId, Guid ownerId, CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.GetStatusAsync(UserId(), applicationId, ownerId, ct), "Owner verification status retrieved."));

    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh(Guid applicationId, Guid ownerId, CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.RefreshAsync(UserId(), applicationId, ownerId, ct), "Owner verification refreshed."));

    [HttpPost("launch")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Launch(Guid applicationId, Guid ownerId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        return Ok(ApiResponses.Ok(await service.LaunchAsync(UserId(), applicationId, ownerId, ct), "Owner verification link issued."));
    }

    private Guid UserId() => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
        ? id : throw new UnauthorizedAccessException("An authenticated account is required.");
}
