using System.Security.Claims;
using KorridorX.Configuration;
using KorridorX.Dtos.Compliance;
using KorridorX.Infrastructure;
using KorridorX.Models.Enums;
using KorridorX.Services.Compliance;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace KorridorX.Controllers;

[ApiController]
[Authorize(Roles = "Admin,SuperAdmin,Compliance")]
[EnableRateLimiting(SecurityRateLimitPolicies.Sensitive)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/admin/compliance/daily-limits")]
public sealed class AdminDailyLimitsController(IAdminDailyLimitService service) : ControllerBase
{
    [HttpGet("options")]
    public async Task<IActionResult> Options(CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.GetOptionsAsync(ct), "Daily limit configuration options retrieved."));

    [HttpGet("jurisdictions")]
    public async Task<IActionResult> Jurisdictions(CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.GetJurisdictionsAsync(ct), "Jurisdictions retrieved."));

    [HttpPost("jurisdictions")]
    public async Task<IActionResult> CreateJurisdiction([FromBody] SaveDailyJurisdictionRequest request, CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.SaveJurisdictionAsync(Actor(), null, request, ct), "Jurisdiction created."));

    [HttpPut("jurisdictions/{id:guid}")]
    public async Task<IActionResult> UpdateJurisdiction(Guid id, [FromBody] SaveDailyJurisdictionRequest request, CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.SaveJurisdictionAsync(Actor(), id, request, ct), "Jurisdiction saved."));

    [HttpGet("policies")]
    public async Task<IActionResult> Policies([FromQuery] Guid? jurisdictionId, [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        var result = await service.GetPoliciesAsync(jurisdictionId, page, pageSize, ct);
        return Ok(ApiResponses.OkPaged(result.Items, result.Meta, "Daily policies retrieved."));
    }
    [HttpPost("policies")]
    public async Task<IActionResult> CreatePolicy([FromBody] SaveDailyPolicyRequest request, CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.SavePolicyAsync(Actor(), null, request, ct), "Policy draft created."));
    [HttpPut("policies/{id:guid}")]
    public async Task<IActionResult> UpdatePolicy(Guid id, [FromBody] SaveDailyPolicyRequest request, CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.SavePolicyAsync(Actor(), id, request, ct), "Policy draft saved."));
    [HttpPost("policies/{id:guid}/publish")]
    public async Task<IActionResult> Publish(Guid id, [FromBody] DailyLimitRevisionRequest request, CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.PublishPolicyAsync(Actor(), id, request, ct), "Policy published for its scheduled midnight."));

    [HttpGet("subjects")]
    public async Task<IActionResult> Subjects([FromQuery] ComplianceDailyLimitSubjectType type, [FromQuery] string? search, CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.SearchSubjectsAsync(type, search, ct), "Financial subjects retrieved."));
    [HttpGet("exclusions/customers")]
    public async Task<IActionResult> ExclusionCustomers([FromQuery] string email, CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.SearchExclusionCustomersAsync(email, ct), "Exclusion customer matches retrieved."));
    [HttpGet("exclusions")]
    public async Task<IActionResult> Exclusions([FromQuery] bool activeOnly = true, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        var rows = await service.GetExclusionsAsync(activeOnly, page, pageSize, ct);
        return Ok(ApiResponses.OkPaged(rows.Items, rows.Meta, "Daily amount-cap exclusions retrieved."));
    }
    [HttpPost("exclusions")]
    public async Task<IActionResult> AddExclusion([FromBody] AddDailyLimitExclusionRequest request, CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.AddExclusionAsync(Actor(), request, ct), "Daily amount-cap exclusion saved."));
    [HttpPost("exclusions/{id:guid}/remove")]
    public async Task<IActionResult> RemoveExclusion(Guid id, [FromBody] RemoveDailyLimitExclusionRequest request, CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.RemoveExclusionAsync(Actor(), id, request, ct), "Daily amount-cap exclusion removed. Recorded spending is preserved."));
    [HttpGet("assignments")]
    public IActionResult Assignments() => ManualAssignmentsRetired();
    [HttpGet("subjects/{type}/{subjectId:guid}/assignment")]
    public IActionResult SubjectAssignment(ComplianceDailyLimitSubjectType type, Guid subjectId) => ManualAssignmentsRetired();
    [HttpPost("assignments")]
    public IActionResult Assign() => ManualAssignmentsRetired();
    private IActionResult ManualAssignmentsRetired() => StatusCode(410, new {
        success = false,
        message = "Manual daily-limit assignments are retired. Policies apply automatically from the customer's stored country and customer type. Use policies for configuration and usage for inspection."
    });
    [HttpGet("subjects/{type}/{subjectId:guid}/usage")]
    public async Task<IActionResult> Usage(ComplianceDailyLimitSubjectType type, Guid subjectId,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        var result = await service.GetUsageAsync(type, subjectId, page, pageSize, ct);
        return Ok(ApiResponses.OkPaged(result.Items, result.Meta, "Frozen daily usage retrieved."));
    }
    [HttpGet("reviews")]
    public async Task<IActionResult> Reviews([FromQuery] bool unresolvedOnly = true, [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        var result = await service.GetReviewsAsync(unresolvedOnly, page, pageSize, ct);
        return Ok(ApiResponses.OkPaged(result.Items, result.Meta, "Late execution reviews retrieved."));
    }
    [HttpPost("reviews/{receiptId:guid}/resolve")]
    public async Task<IActionResult> Resolve(Guid receiptId, [FromBody] ResolveDailyReviewRequest request, CancellationToken ct) =>
        Ok(ApiResponses.Ok(await service.ResolveReviewAsync(Actor(), receiptId, request, ct), "Budget review resolved; actual spend and transaction holds are preserved."));
    [HttpGet("verification-progress")]
    public async Task<IActionResult> Verification([FromQuery] bool owners = false, [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        var result = await service.GetVerificationProgressAsync(owners, page, pageSize, ct);
        return Ok(ApiResponses.OkPaged(result.Items, result.Meta, "Verification progress retrieved."));
    }
    private Guid Actor() => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) && id != Guid.Empty
        ? id : throw new UnauthorizedAccessException("An authenticated operator is required.");
}
