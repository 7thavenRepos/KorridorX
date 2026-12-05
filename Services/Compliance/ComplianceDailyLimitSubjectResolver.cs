using System.Text.Json;
using KorridorX.Data;
using KorridorX.Exceptions;
using KorridorX.Models.Enums;
using Microsoft.EntityFrameworkCore;

namespace KorridorX.Services.Compliance;

internal sealed record ComplianceDailyLimitResolvedSubject(
    CustomerType CustomerType, Guid JurisdictionId, long JurisdictionRevision);

// Resolve global policy from authoritative profile/provider records. Historical
// manual assignments are retained for audit only and never grant an exemption.
internal static class ComplianceDailyLimitSubjectResolver
{
    internal static async Task<ComplianceDailyLimitResolvedSubject> ResolveAsync(
        AppDbContext db, ComplianceDailyLimitSubjectKey subject, bool locked, CancellationToken ct)
    {
        if (locked && db.Database.CurrentTransaction is null)
            throw Invalid("DAILY_LIMIT_CALLER_TRANSACTION_REQUIRED");
        string country;
        CustomerType customerType;
        switch (subject.SubjectType)
        {
            case ComplianceDailyLimitSubjectType.CustomerProfile:
            {
                if (subject.TenantBusinessProfileId.HasValue) throw Invalid("DAILY_LIMIT_SUBJECT_OR_TENANT_INVALID");
                var query = locked ? db.CustomerProfiles.FromSqlInterpolated(
                    $"SELECT * FROM \"CustomerProfiles\" WHERE \"Id\"={subject.SubjectId} FOR SHARE") : db.CustomerProfiles;
                var person = await query.IgnoreQueryFilters().AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == subject.SubjectId && !x.IsDeleted, ct)
                    ?? throw Invalid("DAILY_LIMIT_CUSTOMER_SUBJECT_REQUIRED");
                if (person.CustomerType != CustomerType.Individual)
                    throw Invalid("DAILY_LIMIT_CUSTOMER_CLASSIFICATION_REQUIRED");
                country = person.CountryCode;
                customerType = CustomerType.Individual;
                break;
            }
            case ComplianceDailyLimitSubjectType.BusinessProfile:
            {
                if (subject.TenantBusinessProfileId != subject.SubjectId) throw Invalid("DAILY_LIMIT_SUBJECT_OR_TENANT_INVALID");
                var query = locked ? db.BusinessProfiles.FromSqlInterpolated(
                    $"SELECT * FROM \"BusinessProfiles\" WHERE \"Id\"={subject.SubjectId} FOR SHARE") : db.BusinessProfiles;
                var company = await query.IgnoreQueryFilters().AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == subject.SubjectId && !x.IsDeleted, ct)
                    ?? throw Invalid("DAILY_LIMIT_BUSINESS_SUBJECT_REQUIRED");
                country = company.CountryCode;
                customerType = CustomerType.Business;
                break;
            }
            case ComplianceDailyLimitSubjectType.BusinessCustomer:
            {
                if (!subject.TenantBusinessProfileId.HasValue || subject.TenantBusinessProfileId == Guid.Empty)
                    throw Invalid("DAILY_LIMIT_SUBJECT_OR_TENANT_INVALID");
                var query = locked ? db.BusinessCustomers.FromSqlInterpolated(
                    $"SELECT * FROM \"BusinessCustomers\" WHERE \"Id\"={subject.SubjectId} AND \"BusinessProfileId\"={subject.TenantBusinessProfileId} FOR SHARE") : db.BusinessCustomers;
                var customer = await query.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x =>
                    x.Id == subject.SubjectId && x.BusinessProfileId == subject.TenantBusinessProfileId &&
                    !x.IsDeleted && x.Status == BusinessCustomerStatus.Active, ct)
                    ?? throw Invalid("DAILY_LIMIT_EMBEDDED_SUBJECT_REQUIRES_REVIEW");
                if (!await db.BusinessProfiles.IgnoreQueryFilters().AsNoTracking()
                    .AnyAsync(x => x.Id == customer.BusinessProfileId && !x.IsDeleted, ct))
                    throw Invalid("DAILY_LIMIT_EMBEDDED_SUBJECT_REQUIRES_REVIEW");
                // Tenant business type and client-supplied MetadataJson do not
                // classify an end customer. Use its cached verified provider type.
                var mappings = locked ? db.ProviderCustomers.FromSqlInterpolated(
                    $"SELECT * FROM \"ProviderCustomers\" WHERE \"BusinessCustomerId\"={subject.SubjectId} FOR SHARE") : db.ProviderCustomers;
                var providers = await mappings.IgnoreQueryFilters().AsNoTracking().Where(x =>
                    x.BusinessCustomerId == customer.Id && x.ProviderCode == ProviderCode.Blaaiz && !x.IsDeleted).ToListAsync(ct);
                if (providers.Count != 1 || providers[0].CustomerProfileId.HasValue ||
                    providers[0].BusinessProfileId.HasValue && providers[0].BusinessProfileId != customer.BusinessProfileId ||
                    !string.Equals(providers[0].ProviderStatus, "VERIFIED", StringComparison.OrdinalIgnoreCase))
                    throw Invalid("DAILY_LIMIT_EMBEDDED_VERIFICATION_REQUIRED");
                customerType = ProviderCustomerType(providers[0].MetadataJson, providers[0].ProviderCustomerId);
                country = customer.CountryCode;
                break;
            }
            default: throw Invalid("DAILY_LIMIT_SUBJECT_OR_TENANT_INVALID");
        }
        country = country?.Trim().ToUpperInvariant() ?? "";
        if (country.Length == 0) throw Invalid("DAILY_LIMIT_PROFILE_COUNTRY_REQUIRED");
        if (locked) await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock_shared(hashtextextended({"ComplianceDailyLimit:Country:" + country}, 0))", ct);
        var countries = locked ? db.Countries.FromSqlInterpolated(
            $"SELECT * FROM \"Countries\" WHERE \"Code\"={country} FOR SHARE") : db.Countries;
        if (!await countries.IgnoreQueryFilters().AsNoTracking().AnyAsync(x => x.Code == country && x.IsSupported, ct))
            throw Invalid("DAILY_LIMIT_PROFILE_COUNTRY_REQUIRED");
        var jurisdictions = locked ? db.ComplianceJurisdictions.FromSqlInterpolated(
            $"SELECT * FROM \"ComplianceJurisdictions\" WHERE \"CountryCode\"={country} AND \"IsActive\" AND NOT \"IsDeleted\" FOR SHARE") : db.ComplianceJurisdictions;
        var matches = await jurisdictions.IgnoreQueryFilters().AsNoTracking().Where(x =>
            x.CountryCode == country && x.IsActive && !x.IsDeleted).Take(2).ToListAsync(ct);
        if (matches.Count == 0) throw Invalid("DAILY_LIMIT_JURISDICTION_REQUIRED");
        if (matches.Count != 1) throw Invalid("DAILY_LIMIT_JURISDICTION_AMBIGUOUS");
        return new(customerType, matches[0].Id, matches[0].Revision);
    }

    private static CustomerType ProviderCustomerType(string? json, string providerId)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 131072 || string.IsNullOrWhiteSpace(providerId))
            throw Invalid("DAILY_LIMIT_CUSTOMER_CLASSIFICATION_REQUIRED");
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
            var data = doc.RootElement;
            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("data", out var nested)) data = nested;
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("id", out var id) ||
                id.ValueKind != JsonValueKind.String || id.GetString() != providerId ||
                !data.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
                throw Invalid("DAILY_LIMIT_CUSTOMER_CLASSIFICATION_REQUIRED");
            return type.GetString()?.ToLowerInvariant() switch
            {
                "individual" => CustomerType.Individual,
                "business" => CustomerType.Business,
                _ => throw Invalid("DAILY_LIMIT_CUSTOMER_CLASSIFICATION_REQUIRED")
            };
        }
        catch (JsonException) { throw Invalid("DAILY_LIMIT_CUSTOMER_CLASSIFICATION_REQUIRED"); }
    }

    private static ComplianceLimitExceededException Invalid(string code) =>
        new(code, "Complete the customer profile and global jurisdiction policy before sending. Verification requirements still apply.");
}
