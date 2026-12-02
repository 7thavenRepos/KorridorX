using System.Security.Claims;
using KorridorX.Dtos.Providers;
using KorridorX.Infrastructure;
using KorridorX.Services.Providers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KorridorX.Controllers;

[Authorize]
[ApiController]
[Route("api/customer-profile/me/provider")]
public class ProviderCustomersController : ControllerBase
{
    private readonly IProviderCustomerService _service;
    private readonly KorridorX.Configuration.SignaOptions _signa;

    public ProviderCustomersController(IProviderCustomerService service, Microsoft.Extensions.Options.IOptions<KorridorX.Configuration.SignaOptions>? signa = null)
    {
        _service = service;
        _signa = signa?.Value ?? new();
    }

    [HttpPost("sync")]
    public async Task<IActionResult> Sync(
        [FromBody] SyncProviderCustomerRequestDto request,
        CancellationToken ct)
    {
        if (_signa.IsEnabled)
            throw new InvalidOperationException("Use the hosted verification workflow to synchronize verified identity.");
        var result = await _service.SyncMyCustomerAsync(GetUserId(), request, ct);

        return Ok(ApiResponses.Ok(
            result,
            "Provider customer synchronized successfully."));
    }

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var result = await _service.GetMyProviderCustomerAsync(GetUserId(), ct);

        return Ok(ApiResponses.Ok(
            result,
            "Provider customer retrieved successfully."));
    }

    private Guid GetUserId()
    {
        var value = User.FindFirstValue(ClaimTypes.NameIdentifier);

        if (!Guid.TryParse(value, out var userId))
        {
            throw new UnauthorizedAccessException("Invalid authenticated user.");
        }

        return userId;
    }
}
