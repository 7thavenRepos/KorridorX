using System.Security.Claims;
using KorridorX.Configuration;
using KorridorX.Dtos.Compliance;
using KorridorX.Infrastructure;
using KorridorX.Services.Compliance;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace KorridorX.Controllers;

[Authorize(Roles = "Admin,SuperAdmin,Compliance")]
[EnableRateLimiting(SecurityRateLimitPolicies.Sensitive)]
[ApiController]
[Route("api/admin/business-kyb/applications/{applicationId:guid}/owners/{ownerId:guid}/signa/{attemptId:guid}")]
public sealed class AdminBusinessOwnerSignaController(IBusinessOwnerSignaService service) : ControllerBase
{
    [HttpGet("status")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Status(Guid applicationId, Guid ownerId, Guid attemptId, CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.GetAdminStatusAsync(ActorId(), applicationId, ownerId, attemptId, ct), "Owner verification status retrieved."));

    [HttpPost("handoff")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Handoff(Guid applicationId, Guid ownerId, Guid attemptId,
        [FromBody] BusinessOwnerSignaReasonRequestDto request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        return Ok(ApiResponses.Ok(await service.PrepareHandoffAsync(ActorId(), applicationId, ownerId, attemptId, request.Reason, ct), "Restricted provider handoff prepared."));
    }

    [HttpPost("handoff/record")]
    public async Task<IActionResult> RecordHandoff(Guid applicationId, Guid ownerId, Guid attemptId,
        [FromBody] BusinessOwnerSignaRecordHandoffRequestDto request, CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.RecordHandoffAsync(ActorId(), applicationId, ownerId, attemptId,
            request.Reason, request.ExternalReference, request.ExpectedRevision, ct), "Provider handoff recorded."));

    [HttpPost("bind-session")]
    public async Task<IActionResult> BindSession(Guid applicationId, Guid ownerId, Guid attemptId,
        [FromBody] BusinessOwnerSignaBindSessionRequestDto request, CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.BindSessionAsync(ActorId(), applicationId, ownerId, attemptId,
            request.ProviderSessionId, request.Reason, request.ExpectedRevision, ct), "Provider session validated."));

    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh(Guid applicationId, Guid ownerId, Guid attemptId, CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.RefreshAdminAsync(ActorId(), applicationId, ownerId, attemptId, ct), "Owner verification refreshed."));

    [HttpPost("supersede")]
    public async Task<IActionResult> Supersede(Guid applicationId, Guid ownerId, Guid attemptId,
        [FromBody] BusinessOwnerSignaSupersedeRequestDto request, CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.SupersedeAsync(ActorId(), applicationId, ownerId, attemptId,
            request.Reason, request.ExpectedRevision, ct), "Owner verification superseded."));

    private Guid ActorId() => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
        ? id : throw new UnauthorizedAccessException("An authenticated administrator is required.");
}
