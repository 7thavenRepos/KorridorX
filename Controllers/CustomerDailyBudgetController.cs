using System.Security.Claims;
using KorridorX.Configuration;
using KorridorX.Infrastructure;
using KorridorX.Services.Compliance;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
namespace KorridorX.Controllers;
[Authorize]
[ApiController]
[EnableRateLimiting(SecurityRateLimitPolicies.Sensitive)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/compliance/daily-budget")]
public sealed class CustomerDailyBudgetController(ICustomerDailyBudgetService service) : ControllerBase
{
    [HttpGet("me")]
    public async Task<IActionResult> Personal(CancellationToken ct) => Ok(ApiResponses.Ok(await service.GetPersonalAsync(Actor(), ct), "Daily budget retrieved."));
    [Authorize(Roles = "Business,BusinessAdmin")]
    [HttpGet("business")]
    public async Task<IActionResult> Business(CancellationToken ct) => Ok(ApiResponses.Ok(await service.GetBusinessAsync(Actor(), ct), "Company daily budget retrieved."));
    private Guid Actor() => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) && id != Guid.Empty ? id : throw new UnauthorizedAccessException("Sign in to view your daily budget.");
}
