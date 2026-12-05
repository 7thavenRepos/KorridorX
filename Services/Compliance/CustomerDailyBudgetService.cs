using System.Data;
using KorridorX.Configuration;
using KorridorX.Data;
using KorridorX.Dtos.Compliance;
using KorridorX.Exceptions;
using KorridorX.Models.Compliance;
using KorridorX.Models.Enums;
using KorridorX.Services.BusinessTransfers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
namespace KorridorX.Services.Compliance;

public sealed class CustomerDailyBudgetService(AppDbContext db, IBusinessAccessService businessAccess,
    IOptions<ComplianceDailyLimitOptions> options, TimeProvider clock) : ICustomerDailyBudgetService
{
    public async Task<CustomerDailyBudgetDto> GetPersonalAsync(Guid userId, CancellationToken ct = default)
    {
        Actor(userId);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var person = await db.CustomerProfiles.AsNoTracking().SingleOrDefaultAsync(x =>
            x.UserId == userId && x.CustomerType == CustomerType.Individual && !x.IsDeleted, ct)
            ?? throw new InvalidOperationException("Your individual profile is not available. Complete your profile first.");
        return await ReadAsync(ComplianceDailyLimitSubjectType.CustomerProfile, person.Id, null, CustomerType.Individual, ct);
    }
    public async Task<CustomerDailyBudgetDto> GetBusinessAsync(Guid userId, CancellationToken ct = default)
    {
        Actor(userId);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var access = await businessAccess.GetAccessAsync(userId, ct);
        return await ReadAsync(ComplianceDailyLimitSubjectType.BusinessProfile, access.BusinessProfileId,
            access.BusinessProfileId, CustomerType.Business, ct);
    }
    private async Task<CustomerDailyBudgetDto> ReadAsync(ComplianceDailyLimitSubjectType type, Guid subjectId,
        Guid? tenant, CustomerType customerType, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var scope = type == ComplianceDailyLimitSubjectType.CustomerProfile ? "Individual" : "Company";
        CustomerDailyBudgetDto State(string status, string message) => new(options.Value.IsEnabled,
            status, message, now, ComplianceDailyLimitCalendar.TimeZoneDataVersion, scope);
        if (!options.Value.IsEnabled) return State("Disabled", "Reference-currency daily limits are not active. Existing verification and transaction controls still apply.");
        var review = await db.ComplianceDailyLimitReservations.IgnoreQueryFilters().AsNoTracking().Where(x => x.RequiresOperationalReview)
            .Join(db.ComplianceDailyLimitUsages.IgnoreQueryFilters(), r => r.UsageId, u => u.Id, (r, u) => u)
            .AnyAsync(u => u.SubjectType == type && u.SubjectId == subjectId, ct);
        ComplianceDailyLimitResolvedSubject subjectPolicy;
        try { subjectPolicy = await ComplianceDailyLimitSubjectResolver.ResolveAsync(db, new(type, subjectId, tenant), false, ct); }
        catch (ComplianceLimitExceededException)
        { return State(review ? "ReviewRequired" : "ConfigurationPending", "Complete your profile country and the global jurisdiction policy. Your daily limit is selected automatically."); }
        if (subjectPolicy.CustomerType != customerType)
            return State("ReviewRequired", "Your customer classification needs review. Contact support.");
        var exclusion = await ComplianceDailyLimitExclusionPolicy.ActiveAsync(db, new(type, subjectId, tenant), false, ct);
        var jurisdiction = await db.ComplianceJurisdictions.IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == subjectPolicy.JurisdictionId, ct);
        if (jurisdiction is null || jurisdiction.IsDeleted || !jurisdiction.IsActive)
            return State("ConfigurationPending", "Your daily-limit jurisdiction is not ready. Contact support.");
        var open = await db.ComplianceDailyLimitUsages.IgnoreQueryFilters().AsNoTracking().Where(x =>
            x.SubjectType == type && x.SubjectId == subjectId && x.WindowStartUtc <= now && x.WindowEndUtc > now).ToListAsync(ct);
        if (open.Count > 1) return State("ReviewRequired", "Your daily usage needs reconciliation. Contact support.");
        var usage = open.SingleOrDefault();
        var policy = usage is null
            ? await db.ComplianceDailyLimitPolicyVersions.IgnoreQueryFilters().AsNoTracking().Where(x =>
                x.JurisdictionId == subjectPolicy.JurisdictionId && x.CustomerType == customerType && !x.IsDeleted &&
                x.Status == ComplianceDailyLimitPolicyStatus.Published && x.EffectiveFromUtc <= now)
                .OrderByDescending(x => x.EffectiveFromUtc).FirstOrDefaultAsync(ct)
            : await db.ComplianceDailyLimitPolicyVersions.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x => x.Id == usage.OpeningPolicyVersionId, ct);
        if (policy is null) return State("ConfigurationPending", "Your daily-limit policy is not configured. Contact support.");
        if (policy.IsDeleted || policy.JurisdictionId != subjectPolicy.JurisdictionId || policy.CustomerType != customerType ||
            policy.PublishedAtUtc is null || policy.PublishedByUserId is null || policy.TimeZoneId != jurisdiction.TimeZoneId ||
            policy.Status is not (ComplianceDailyLimitPolicyStatus.Published or ComplianceDailyLimitPolicyStatus.Retired))
            return State("ReviewRequired", "Your recorded daily policy needs review. Contact support.");
        ComplianceDailyLimitWindow window;
        try { window = usage is null ? ComplianceDailyLimitCalendar.GetWindow(now, policy.TimeZoneId) : new(usage.UsageDate, usage.TimeZoneId, usage.WindowStartUtc, usage.WindowEndUtc); }
        catch (Exception ex) when (ex is ArgumentException or TimeZoneNotFoundException or InvalidOperationException)
        { return State("ReviewRequired", "Your jurisdiction day needs review. Contact support."); }
        if (usage is not null && (usage.IsDeleted || usage.TenantBusinessProfileId != tenant || usage.CustomerType != customerType ||
            usage.JurisdictionId != subjectPolicy.JurisdictionId || usage.ReferenceCurrencyCode != policy.ReferenceCurrencyCode ||
            usage.TimeZoneId != policy.TimeZoneId || usage.UsageDate != window.UsageDate ||
            usage.WindowStartUtc != window.WindowStartUtc || usage.WindowEndUtc != window.WindowEndUtc))
            return State("ReviewRequired", "Your frozen usage needs reconciliation. Contact support.");
        if (policy.EffectiveFromUtc > window.WindowStartUtc || (usage is null && await db.ComplianceDailyLimitUsages.IgnoreQueryFilters()
            .AnyAsync(x => x.SubjectType == type && x.SubjectId == subjectId && (x.UsageDate == window.UsageDate ||
                x.WindowStartUtc < window.WindowEndUtc && x.WindowEndUtc > window.WindowStartUtc), ct)))
            return State("ReviewRequired", "Your daily history needs review. Contact support.");
        if (!await db.Assets.AsNoTracking().AnyAsync(x => x.Code == policy.ReferenceCurrencyCode && x.IsSupported && x.Type == AssetType.Fiat, ct))
            return State("ConfigurationPending", "Your reference currency is unavailable. Contact support.");
        var consumed = usage?.ConsumedAmount ?? 0m; var reserved = usage?.ReservedAmount ?? 0m;
        decimal remaining;
        try { remaining = ComplianceDailyLimitMath.Remaining(policy.DailyLimit, consumed, reserved); }
        catch (Exception ex) when (ex is InvalidOperationException or OverflowException or ArgumentException)
        { return State("ReviewRequired", "Your daily totals need review. Contact support."); }
        return new(true, review ? "ReviewRequired" : exclusion is not null ? "Excluded" : "Available", review ? "A payment outcome needs review. Contact support before sending." :
            exclusion is not null ? "Excluded from the daily amount cap. Verification, balance and other payment controls still apply." :
            "Shared across applicable currencies and channels. Verification and payment eligibility still apply.", now,
            ComplianceDailyLimitCalendar.TimeZoneDataVersion, scope, policy.ReferenceCurrencyCode, exclusion is null ? AdminDailyLimitRules.Money(policy.DailyLimit) : null,
            AdminDailyLimitRules.Money(consumed), AdminDailyLimitRules.Money(reserved), exclusion is null ? AdminDailyLimitRules.Money(remaining) : null,
            window.UsageDate, window.TimeZoneId, window.WindowStartUtc, window.WindowEndUtc, policy.Version) { IsExcluded = exclusion is not null };
    }
    private static void Actor(Guid id) { if (id == Guid.Empty) throw new UnauthorizedAccessException("Sign in to view your daily budget."); }
}
