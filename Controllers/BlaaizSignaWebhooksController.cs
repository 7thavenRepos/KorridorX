using KorridorX.Configuration;
using KorridorX.Infrastructure;
using KorridorX.Services.Webhooks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace KorridorX.Controllers;

[AllowAnonymous]
[EnableRateLimiting(SecurityRateLimitPolicies.Webhook)]
[ApiController]
[Route("api/webhooks/blaaiz/kyc")]
public sealed class BlaaizSignaWebhooksController(ISignaWebhookService service) : ControllerBase
{
    [HttpPost]
    [RequestSizeLimit(SignaWebhookService.MaximumPayloadBytes)]
    public async Task<IActionResult> Receive(CancellationToken ct)
    {
        if (!Request.Headers.TryGetValue("x-blaaiz-signature", out var signatures) || signatures.Count != 1 ||
            !Request.Headers.TryGetValue("x-blaaiz-timestamp", out var timestamps) || timestamps.Count != 1)
            return Unauthorized();
        if (Request.ContentLength > SignaWebhookService.MaximumPayloadBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge);

        // Do not use StreamReader/model binding: signature verification needs
        // the exact raw bytes, including all whitespace and UTF-8 sequences.
        using var body = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var count = await Request.Body.ReadAsync(buffer.AsMemory(), ct);
            if (count == 0)
                break;
            if (body.Length + count > SignaWebhookService.MaximumPayloadBytes)
                return StatusCode(StatusCodes.Status413PayloadTooLarge);
            await body.WriteAsync(buffer.AsMemory(0, count), ct);
        }

        try
        {
            var result = await service.EnqueueAsync(body.ToArray(), signatures[0], timestamps[0], ct);
            return Ok(ApiResponses.Ok(result, "Verification notification accepted."));
        }
        catch (UnauthorizedAccessException)
        {
            return Unauthorized();
        }
        catch (ArgumentException)
        {
            return BadRequest(new { message = "Invalid verification notification." });
        }
    }
}
