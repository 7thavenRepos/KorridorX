using System.Net.Mail;
using KorridorX.Dtos.Compliance;
using KorridorX.Extensions;
using KorridorX.Infrastructure;
using KorridorX.Models.Compliance;
using KorridorX.Models.Enums;
using Microsoft.EntityFrameworkCore;

namespace KorridorX.Services.Compliance;

public sealed partial class AdminDailyLimitService
{
    public async Task<IReadOnlyList<DailyLimitExclusionCustomerDto>> SearchExclusionCustomersAsync(string email, CancellationToken ct = default)
    {
        email = email?.Trim() ?? "";
        if (email.Length > 254 || !MailAddress.TryCreate(email, out var parsed) || parsed.Address != email)
            throw new InvalidOperationException("Enter the customer's complete registered email address.");
        var normalized = email.ToUpperInvariant();
        // Identity's NormalizedEmail index and the three functional email
        // indexes avoid a wildcard scan of a multimillion-customer database.
        var users = await db.Users.AsNoTracking().Where(x => x.NormalizedEmail == normalized)
            .Select(x => x.Id).Take(20).ToListAsync(ct);
        var people = await db.CustomerProfiles.AsNoTracking().Where(x => !x.IsDeleted && x.CustomerType == CustomerType.Individual &&
                (users.Contains(x.UserId) || x.Email != null && x.Email.Trim().ToUpper() == normalized))
            .OrderBy(x => x.Id).Take(20).Select(x => new ExclusionSubject(ComplianceDailyLimitSubjectType.CustomerProfile,
                x.Id, null, x.FirstName + " " + x.LastName, x.Email ?? x.User.Email, x.CountryCode)).ToListAsync(ct);
        var companies = await db.BusinessProfiles.AsNoTracking().Where(x => !x.IsDeleted &&
                (users.Contains(x.OwnerUserId) || x.ContactEmail != null && x.ContactEmail.Trim().ToUpper() == normalized))
            .OrderBy(x => x.Id).Take(20).Select(x => new ExclusionSubject(ComplianceDailyLimitSubjectType.BusinessProfile,
                x.Id, x.Id, x.BusinessName, x.ContactEmail ?? x.OwnerUser.Email, x.CountryCode)).ToListAsync(ct);
        var embedded = await db.BusinessCustomers.AsNoTracking().Where(x => !x.IsDeleted && x.Email != null &&
                x.Email.Trim().ToUpper() == normalized && !x.BusinessProfile.IsDeleted)
            .OrderBy(x => x.Id).Take(20).Select(x => new ExclusionSubject(ComplianceDailyLimitSubjectType.BusinessCustomer,
                x.Id, x.BusinessProfileId, x.DisplayName, x.Email, x.CountryCode)).ToListAsync(ct);
        var subjects = people.Concat(companies).Concat(embedded).ToList();
        var ids = subjects.Select(x => x.Id).ToArray();
        var exclusions = await db.ComplianceDailyLimitExclusions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => ids.Contains(x.SubjectId)).ToListAsync(ct);
        return subjects.Select(s =>
        {
            var e = exclusions.SingleOrDefault(x => x.SubjectType == s.Type && x.SubjectId == s.Id);
            return new DailyLimitExclusionCustomerDto(s.Type, s.Id, s.Tenant, s.Name, s.Email, s.Country,
                e?.Id, e is { IsActive: true, IsDeleted: false }, e?.Revision ?? 0);
        }).ToArray();
    }

    public async Task<PagedResult<AdminDailyLimitExclusionDto>> GetExclusionsAsync(bool activeOnly, int page, int pageSize, CancellationToken ct = default)
    {
        Page(page);
        var rows = await db.ComplianceDailyLimitExclusions.AsNoTracking().Where(x => !x.IsDeleted && (!activeOnly || x.IsActive))
            .OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id).PaginateAsync(page, pageSize, ct);
        var items = new List<AdminDailyLimitExclusionDto>();
        // One page only, with primary-key lookups; never load all customers.
        foreach (var row in rows.Items) items.Add(await ExclusionDtoAsync(row, ct));
        return new() { Meta = rows.Meta, Items = items };
    }

    public async Task<AdminDailyLimitExclusionDto> AddExclusionAsync(Guid actorId, AddDailyLimitExclusionRequest request, CancellationToken ct = default)
    {
        Actor(actorId); AdminDailyLimitRules.Subject(request.SubjectType, request.SubjectId);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await SubjectLockAsync(request.SubjectType, request.SubjectId, ct);
        var subject = await ExclusionSubjectAsync(request.SubjectType, request.SubjectId, ct);
        var row = await db.ComplianceDailyLimitExclusions.FromSqlInterpolated(
            $"SELECT * FROM \"ComplianceDailyLimitExclusions\" WHERE \"SubjectType\"={(int)request.SubjectType} AND \"SubjectId\"={request.SubjectId} FOR UPDATE")
            .IgnoreQueryFilters().SingleOrDefaultAsync(ct);
        if (row is null)
        {
            if (request.ExpectedRevision != 0) throw new InvalidOperationException("Refresh the exclusion search and try again.");
            row = new() { SubjectType = subject.Type, SubjectId = subject.Id, TenantBusinessProfileId = subject.Tenant,
                CreatedAt = Now, CreatedByUserId = actorId, IsActive = true };
            db.ComplianceDailyLimitExclusions.Add(row);
        }
        else
        {
            await db.Entry(row).ReloadAsync(ct);
            AdminDailyLimitRules.Revision(request.ExpectedRevision, row.Revision);
            if (row.TenantBusinessProfileId != subject.Tenant) throw new InvalidOperationException("Customer ownership needs review.");
            if (row.IsActive && !row.IsDeleted) return await ExclusionDtoAsync(row, ct);
            row.IsActive = true; row.IsDeleted = false; row.DeletedAt = null; row.DeletedByUserId = null; row.Revision++;
        }
        row.LastUpdatedAt = Now; row.LastUpdatedByUserId = actorId;
        Stage(actorId, "DAILY_LIMIT_EXCLUSION_ADDED", nameof(ComplianceDailyLimitExclusion), row.Id, null,
            new { row.SubjectType, row.SubjectId, row.TenantBusinessProfileId, row.IsActive, row.Revision },
            new { Reason = "Administrator added a customer to the daily amount-cap exclusion list. Other payment and verification controls remain applicable." });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return await ExclusionDtoAsync(row, ct);
    }

    public async Task<AdminDailyLimitExclusionDto> RemoveExclusionAsync(Guid actorId, Guid id, RemoveDailyLimitExclusionRequest request, CancellationToken ct = default)
    {
        Actor(actorId);
        var original = await db.ComplianceDailyLimitExclusions.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new InvalidOperationException("Exclusion not found.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await SubjectLockAsync(original.SubjectType, original.SubjectId, ct);
        var row = await db.ComplianceDailyLimitExclusions.FromSqlInterpolated(
            $"SELECT * FROM \"ComplianceDailyLimitExclusions\" WHERE \"Id\"={id} FOR UPDATE").IgnoreQueryFilters().SingleAsync(ct);
        await db.Entry(row).ReloadAsync(ct);
        AdminDailyLimitRules.Revision(request.ExpectedRevision, row.Revision);
        if (!row.IsActive) return await ExclusionDtoAsync(row, ct);
        row.IsActive = false; row.Revision++; row.LastUpdatedAt = Now; row.LastUpdatedByUserId = actorId;
        Stage(actorId, "DAILY_LIMIT_EXCLUSION_REMOVED", nameof(ComplianceDailyLimitExclusion), row.Id,
            new { IsActive = true }, new { row.IsActive, row.Revision },
            new { Reason = "Administrator removed the customer from the daily amount-cap exclusion list. Recorded spending and reservations are preserved." });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return await ExclusionDtoAsync(row, ct);
    }

    private async Task<ExclusionSubject> ExclusionSubjectAsync(ComplianceDailyLimitSubjectType type, Guid id, CancellationToken ct)
    {
        if (type == ComplianceDailyLimitSubjectType.CustomerProfile)
            return await db.CustomerProfiles.AsNoTracking().Where(x => x.Id == id && !x.IsDeleted && x.CustomerType == CustomerType.Individual)
                .Select(x => new ExclusionSubject(type, x.Id, null, x.FirstName + " " + x.LastName, x.Email ?? x.User.Email, x.CountryCode)).SingleOrDefaultAsync(ct)
                ?? throw new InvalidOperationException("Individual customer not found.");
        if (type == ComplianceDailyLimitSubjectType.BusinessProfile)
            return await db.BusinessProfiles.AsNoTracking().Where(x => x.Id == id && !x.IsDeleted)
                .Select(x => new ExclusionSubject(type, x.Id, x.Id, x.BusinessName, x.ContactEmail ?? x.OwnerUser.Email, x.CountryCode)).SingleOrDefaultAsync(ct)
                ?? throw new InvalidOperationException("Business customer not found.");
        return await db.BusinessCustomers.AsNoTracking().Where(x => x.Id == id && !x.IsDeleted && !x.BusinessProfile.IsDeleted)
            .Select(x => new ExclusionSubject(type, x.Id, x.BusinessProfileId, x.DisplayName, x.Email, x.CountryCode)).SingleOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("Embedded customer not found.");
    }

    private async Task<AdminDailyLimitExclusionDto> ExclusionDtoAsync(ComplianceDailyLimitExclusion row, CancellationToken ct)
    {
        ExclusionSubject? subject = null;
        try { subject = await ExclusionSubjectAsync(row.SubjectType, row.SubjectId, ct); }
        catch (InvalidOperationException) { /* Retain audit visibility for a removed profile. */ }
        return new(row.Id, row.SubjectType, row.SubjectId, subject?.Name ?? "Removed customer",
            subject?.Email, subject?.Country ?? "", row.IsActive, row.Revision, row.CreatedAt, row.LastUpdatedAt);
    }
    private sealed record ExclusionSubject(ComplianceDailyLimitSubjectType Type, Guid Id, Guid? Tenant, string Name, string? Email, string Country);
}
