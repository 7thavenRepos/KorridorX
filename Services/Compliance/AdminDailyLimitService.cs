using KorridorX.Configuration;
using KorridorX.Data;
using KorridorX.Dtos.Audit;
using KorridorX.Dtos.Compliance;
using KorridorX.Extensions;
using KorridorX.Infrastructure;
using KorridorX.Models.Compliance;
using KorridorX.Models.Enums;
using KorridorX.Models.WalletWithdrawals;
using KorridorX.Services.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NodaTime;

namespace KorridorX.Services.Compliance;

public sealed class AdminDailyLimitService(AppDbContext db, IAuditService audit,
    IOptions<ComplianceDailyLimitOptions> options, TimeProvider clock) : IAdminDailyLimitService
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<AdminDailyLimitOptionsDto> GetOptionsAsync(CancellationToken ct = default) => new(
        options.Value.IsEnabled, Now, ComplianceDailyLimitCalendar.TimeZoneDataVersion,
        DateTimeZoneProviders.Tzdb.Ids.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
        await db.Countries.AsNoTracking().Where(x => x.IsSupported).OrderBy(x => x.Name)
            .Select(x => new DailyLimitCountryOption(x.Code, x.Name)).ToListAsync(ct),
        await db.Assets.AsNoTracking().Where(x => x.IsSupported && x.Type == AssetType.Fiat).OrderBy(x => x.Code)
            .Select(x => new DailyLimitAssetOption(x.Code, x.Name, x.DecimalPlaces)).ToListAsync(ct));

    public async Task<IReadOnlyList<AdminJurisdictionDto>> GetJurisdictionsAsync(CancellationToken ct = default) =>
        await db.ComplianceJurisdictions.AsNoTracking().Where(x => !x.IsDeleted).OrderBy(x => x.Name)
            .Select(x => new AdminJurisdictionDto(x.Id, x.Code, x.Name, x.CountryCode, x.TimeZoneId, x.IsActive, x.Revision,
                db.ComplianceDailyLimitPolicyVersions.IgnoreQueryFilters().Any(p => p.JurisdictionId == x.Id && p.PublishedAtUtc != null) ||
                db.ComplianceDailyLimitSubjectAssignments.IgnoreQueryFilters().Any(a => a.JurisdictionId == x.Id) ||
                db.ComplianceDailyLimitUsages.IgnoreQueryFilters().Any(u => u.JurisdictionId == x.Id)))
            .ToListAsync(ct);

    public async Task<AdminJurisdictionDto> SaveJurisdictionAsync(Guid actorId, Guid? id,
        SaveDailyJurisdictionRequest request, CancellationToken ct = default)
    {
        Actor(actorId); var reason = AdminDailyLimitRules.Text(request.Reason, 1000, "Reason");
        var code = AdminDailyLimitRules.Text(request.Code, 50, "Jurisdiction code").ToUpperInvariant();
        if (!System.Text.RegularExpressions.Regex.IsMatch(code, "^[A-Z0-9][A-Z0-9_-]*$"))
            throw new InvalidOperationException("Use letters, digits, underscores or hyphens for the jurisdiction code.");
        var name = AdminDailyLimitRules.Text(request.Name, 150, "Jurisdiction name");
        var country = AdminDailyLimitRules.Text(request.CountryCode, 10, "Country").ToUpperInvariant();
        var zone = AdminDailyLimitRules.Text(request.TimeZoneId, 100, "Timezone");
        _ = AdminDailyLimitRules.Midnight(DateOnly.FromDateTime(Now), zone);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var lockKey = "ComplianceDailyLimit:JurisdictionCode:" + code;
        await LockAsync(lockKey, ct);
        ComplianceJurisdiction row;
        if (id.HasValue)
        {
            row = await db.ComplianceJurisdictions.FromSqlInterpolated(
                $"SELECT * FROM \"ComplianceJurisdictions\" WHERE \"Id\"={id.Value} FOR UPDATE")
                .SingleOrDefaultAsync(x => !x.IsDeleted, ct) ?? throw new InvalidOperationException("Jurisdiction not found.");
            await db.Entry(row).ReloadAsync(ct);
            AdminDailyLimitRules.Revision(request.ExpectedRevision, row.Revision);
        }
        else
        {
            if (request.ExpectedRevision != 0) throw new InvalidOperationException("A new jurisdiction starts at revision zero.");
            row = new ComplianceJurisdiction { CreatedByUserId = actorId };
        }
        if (!await db.Countries.FromSqlInterpolated($"SELECT * FROM \"Countries\" WHERE \"Code\"={country} FOR SHARE")
                .AsNoTracking().AnyAsync(x => x.IsSupported, ct))
            throw new InvalidOperationException("Choose a supported country from master data.");
        var locked = id.HasValue && await JurisdictionIdentityLockedAsync(row.Id, ct);
        if (locked && (row.Code != code || row.CountryCode != country || row.TimeZoneId != zone))
            throw new InvalidOperationException("The code, country and timezone are fixed once this jurisdiction is assigned or published.");
        if (await db.ComplianceJurisdictions.IgnoreQueryFilters().AnyAsync(x => x.Code == code && x.Id != row.Id, ct))
            throw new InvalidOperationException("This jurisdiction code already exists, including retained history.");
        var before = id.HasValue ? new { row.Code, row.Name, row.CountryCode, row.TimeZoneId, row.IsActive, row.Revision } : null;
        row.Code = code; row.Name = name; row.CountryCode = country; row.TimeZoneId = zone; row.IsActive = request.IsActive;
        if (id.HasValue) row.Revision++; else db.ComplianceJurisdictions.Add(row);
        row.LastUpdatedAt = Now; row.LastUpdatedByUserId = actorId;
        Stage(actorId, "DAILY_LIMIT_JURISDICTION_SAVED", nameof(ComplianceJurisdiction), row.Id,
            before, new { row.Code, row.Name, row.CountryCode, row.TimeZoneId, row.IsActive, row.Revision }, new { Reason = reason });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return new(row.Id, row.Code, row.Name, row.CountryCode, row.TimeZoneId, row.IsActive, row.Revision, locked);
    }

    public async Task<PagedResult<AdminDailyPolicyDto>> GetPoliciesAsync(Guid? jurisdictionId, int page,
        int pageSize, CancellationToken ct = default)
    {
        Page(page);
        var query = from p in db.ComplianceDailyLimitPolicyVersions.AsNoTracking()
                    join j in db.ComplianceJurisdictions.AsNoTracking() on p.JurisdictionId equals j.Id
                    where !p.IsDeleted && (!jurisdictionId.HasValue || p.JurisdictionId == jurisdictionId)
                    orderby p.EffectiveFromUtc descending, p.Version descending, p.Id
                    select new { Policy = p, Name = j.Name };
        var result = await query.PaginateAsync(page, pageSize, ct);
        return new() { Meta = result.Meta, Items = result.Items.Select(x => Policy(x.Policy, x.Name)).ToList() };
    }

    public async Task<AdminDailyPolicyDto> SavePolicyAsync(Guid actorId, Guid? id, SaveDailyPolicyRequest request,
        CancellationToken ct = default)
    {
        Actor(actorId); AdminDailyLimitRules.CustomerType(request.CustomerType);
        var amount = AdminDailyLimitRules.Amount(request.DailyLimit);
        var currency = AdminDailyLimitRules.Text(request.ReferenceCurrencyCode, 20, "Reference currency").ToUpperInvariant();
        var reason = AdminDailyLimitRules.Text(request.Reason, 1000, "Reason");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var jurisdiction = await JurisdictionForUpdateAsync(request.JurisdictionId, ct);
        var effective = AdminDailyLimitRules.Midnight(request.EffectiveDate, jurisdiction.TimeZoneId);
        if (effective <= Now) throw new InvalidOperationException("Choose a future jurisdiction midnight for this policy.");
        var asset = await db.Assets.FromSqlInterpolated($"SELECT * FROM \"Assets\" WHERE \"Code\"={currency} FOR SHARE")
            .AsNoTracking().SingleOrDefaultAsync(ct);
        if (asset is null || !asset.IsSupported || asset.Type != AssetType.Fiat || asset.DecimalPlaces is < 0 or > 18 ||
            decimal.Round(amount, asset.DecimalPlaces) != amount)
            throw new InvalidOperationException("Choose a supported fiat reference currency and an amount within its decimal precision.");
        ComplianceDailyLimitPolicyVersion row;
        if (id.HasValue)
        {
            row = await db.ComplianceDailyLimitPolicyVersions.FromSqlInterpolated(
                $"SELECT * FROM \"ComplianceDailyLimitPolicyVersions\" WHERE \"Id\"={id.Value} FOR UPDATE")
                .SingleOrDefaultAsync(x => !x.IsDeleted, ct) ?? throw new InvalidOperationException("Policy not found.");
            await db.Entry(row).ReloadAsync(ct);
            AdminDailyLimitRules.Revision(request.ExpectedRevision, row.Revision);
            if (row.Status != ComplianceDailyLimitPolicyStatus.Draft || row.PublishedAtUtc.HasValue)
                throw new InvalidOperationException("Published policy values are immutable. Create a new draft version.");
            if (row.JurisdictionId != jurisdiction.Id || row.CustomerType != request.CustomerType)
                throw new InvalidOperationException("A draft cannot change its jurisdiction or customer type. Create a new draft.");
        }
        else
        {
            if (request.ExpectedRevision != 0) throw new InvalidOperationException("A new draft starts at revision zero.");
            var version = (await db.ComplianceDailyLimitPolicyVersions.IgnoreQueryFilters()
                .Where(x => x.JurisdictionId == jurisdiction.Id && x.CustomerType == request.CustomerType)
                .MaxAsync(x => (int?)x.Version, ct) ?? 0) + 1;
            row = new() { JurisdictionId = jurisdiction.Id, CustomerType = request.CustomerType,
                Version = version, CreatedByUserId = actorId };
        }
        var before = id.HasValue ? new { row.ReferenceCurrencyCode, row.DailyLimit, row.EffectiveFromUtc, row.Revision } : null;
        row.ReferenceCurrencyCode = currency; row.DailyLimit = amount; row.TimeZoneId = jurisdiction.TimeZoneId;
        row.EffectiveFromUtc = effective; row.LastUpdatedAt = Now; row.LastUpdatedByUserId = actorId;
        if (id.HasValue) row.Revision++; else db.ComplianceDailyLimitPolicyVersions.Add(row);
        Stage(actorId, "DAILY_LIMIT_POLICY_DRAFT_SAVED", nameof(ComplianceDailyLimitPolicyVersion), row.Id,
            before, new { row.JurisdictionId, row.CustomerType, row.Version, row.ReferenceCurrencyCode,
                row.DailyLimit, row.TimeZoneId, row.EffectiveFromUtc, row.Revision }, new { Reason = reason });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return Policy(row, jurisdiction.Name);
    }

    public async Task<AdminDailyPolicyDto> PublishPolicyAsync(Guid actorId, Guid id,
        DailyLimitRevisionRequest request, CancellationToken ct = default)
    {
        Actor(actorId); var reason = AdminDailyLimitRules.Text(request.Reason, 1000, "Reason");
        var preview = await db.ComplianceDailyLimitPolicyVersions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && !x.IsDeleted, ct)
            ?? throw new InvalidOperationException("Policy not found.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Same order as admission: jurisdiction before policy. Never retire the
        // current policy merely because a future replacement is published.
        var jurisdiction = await JurisdictionForUpdateAsync(preview.JurisdictionId, ct);
        var row = await db.ComplianceDailyLimitPolicyVersions.FromSqlInterpolated(
            $"SELECT * FROM \"ComplianceDailyLimitPolicyVersions\" WHERE \"Id\"={id} FOR UPDATE").SingleAsync(ct);
        await db.Entry(row).ReloadAsync(ct);
        AdminDailyLimitRules.Revision(request.ExpectedRevision, row.Revision);
        if (row.IsDeleted || row.JurisdictionId != jurisdiction.Id || row.Status != ComplianceDailyLimitPolicyStatus.Draft || row.PublishedAtUtc != null)
            throw new InvalidOperationException("Only a current draft can be published.");
        if (!jurisdiction.IsActive || jurisdiction.TimeZoneId != row.TimeZoneId || row.EffectiveFromUtc <= Now ||
            ComplianceDailyLimitCalendar.GetWindow(row.EffectiveFromUtc, row.TimeZoneId).WindowStartUtc != row.EffectiveFromUtc)
            throw new InvalidOperationException("Publishing requires an active jurisdiction and a future midnight in its fixed timezone.");
        var currency = await db.Assets.FromSqlInterpolated(
            $"SELECT * FROM \"Assets\" WHERE \"Code\"={row.ReferenceCurrencyCode} FOR SHARE").AsNoTracking().SingleOrDefaultAsync(ct);
        if (currency is null || !currency.IsSupported || currency.Type != AssetType.Fiat || currency.DecimalPlaces is < 0 or > 18 ||
            decimal.Round(row.DailyLimit, currency.DecimalPlaces) != row.DailyLimit)
            throw new InvalidOperationException("Reference currency or amount eligibility changed. Review the draft.");
        if (await db.ComplianceDailyLimitPolicyVersions.IgnoreQueryFilters().AnyAsync(x => x.Id != row.Id &&
            x.JurisdictionId == row.JurisdictionId && x.CustomerType == row.CustomerType &&
            x.PublishedAtUtc != null && x.EffectiveFromUtc == row.EffectiveFromUtc, ct))
            throw new InvalidOperationException("A published policy already occupies this effective midnight.");
        row.Status = ComplianceDailyLimitPolicyStatus.Published; row.PublishedAtUtc = Now; row.PublishedByUserId = actorId;
        row.Revision++; row.LastUpdatedAt = Now; row.LastUpdatedByUserId = actorId;
        Stage(actorId, "DAILY_LIMIT_POLICY_PUBLISHED", nameof(ComplianceDailyLimitPolicyVersion), row.Id,
            new { Status = "Draft", Revision = request.ExpectedRevision }, new { row.Status, row.Revision,
                row.EffectiveFromUtc, row.DailyLimit, row.ReferenceCurrencyCode }, new { Reason = reason });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return Policy(row, jurisdiction.Name);
    }

    public async Task<IReadOnlyList<DailyLimitSubjectOption>> SearchSubjectsAsync(ComplianceDailyLimitSubjectType type,
        string? search, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(type)) throw new InvalidOperationException("Choose a valid financial subject type.");
        var text = search?.Trim() ?? "";
        if (text.Length > 100) throw new InvalidOperationException("Search must be at most 100 characters.");
        if (type == ComplianceDailyLimitSubjectType.CustomerProfile)
            return await db.CustomerProfiles.AsNoTracking().Where(x => !x.IsDeleted && x.CustomerType == CustomerType.Individual && (text == "" ||
                x.FirstName.Contains(text) || x.LastName.Contains(text) || (x.Email != null && x.Email.Contains(text))))
                .OrderBy(x => x.LastName).ThenBy(x => x.Id).Take(30)
                .Select(x => new DailyLimitSubjectOption(type, x.Id, null, x.FirstName + " " + x.LastName,
                    x.CountryCode, CustomerType.Individual)).ToListAsync(ct);
        if (type == ComplianceDailyLimitSubjectType.BusinessProfile)
            return await db.BusinessProfiles.AsNoTracking().Where(x => !x.IsDeleted && (text == "" || x.BusinessName.Contains(text)))
                .OrderBy(x => x.BusinessName).ThenBy(x => x.Id).Take(30)
                .Select(x => new DailyLimitSubjectOption(type, x.Id, x.Id, x.BusinessName, x.CountryCode, CustomerType.Business)).ToListAsync(ct);
        return await db.BusinessCustomers.AsNoTracking().Where(x => !x.IsDeleted && db.BusinessProfiles.Any(b => b.Id == x.BusinessProfileId && !b.IsDeleted) && (text == "" ||
                x.DisplayName.Contains(text) || x.ExternalReference.Contains(text)))
            .OrderBy(x => x.DisplayName).ThenBy(x => x.Id).Take(30)
            .Select(x => new DailyLimitSubjectOption(type, x.Id, x.BusinessProfileId, x.DisplayName,
                x.CountryCode, null)).ToListAsync(ct);
    }

    public async Task<PagedResult<AdminDailyAssignmentDto>> GetAssignmentsAsync(int page, int pageSize, CancellationToken ct = default)
    {
        Page(page);
        return await (from a in db.ComplianceDailyLimitSubjectAssignments.AsNoTracking()
                      join j in db.ComplianceJurisdictions.AsNoTracking() on a.JurisdictionId equals j.Id
                      where !a.IsDeleted orderby a.AssignedAtUtc descending, a.Id
                      select new AdminDailyAssignmentDto(a.Id, a.SubjectType, a.SubjectId, a.TenantBusinessProfileId,
                          a.CustomerType, a.JurisdictionId, j.Name, a.IsActive, a.Revision, a.AssignmentReason,
                          a.EvidenceReference, a.AssignedAtUtc, a.AssignedByUserId)).PaginateAsync(page, pageSize, ct);
    }

    public async Task<IReadOnlyList<AdminDailyAssignmentDto>> GetSubjectAssignmentAsync(ComplianceDailyLimitSubjectType type,
        Guid subjectId, CancellationToken ct = default)
    {
        AdminDailyLimitRules.Subject(type, subjectId);
        return await (from a in db.ComplianceDailyLimitSubjectAssignments.AsNoTracking()
                      join j in db.ComplianceJurisdictions.AsNoTracking() on a.JurisdictionId equals j.Id
                      where !a.IsDeleted && a.SubjectType == type && a.SubjectId == subjectId
                      select new AdminDailyAssignmentDto(a.Id, a.SubjectType, a.SubjectId, a.TenantBusinessProfileId,
                          a.CustomerType, a.JurisdictionId, j.Name, a.IsActive, a.Revision, a.AssignmentReason,
                          a.EvidenceReference, a.AssignedAtUtc, a.AssignedByUserId)).ToListAsync(ct);
    }

    public async Task<AdminDailyAssignmentDto> SaveAssignmentAsync(Guid actorId, SaveDailyAssignmentRequest request, CancellationToken ct = default)
    {
        Actor(actorId); AdminDailyLimitRules.Subject(request.SubjectType, request.SubjectId);
        AdminDailyLimitRules.CustomerType(request.CustomerType);
        var reason = AdminDailyLimitRules.Text(request.Reason, 1000, "Reason");
        var evidence = AdminDailyLimitRules.Text(request.EvidenceReference, 200, "Evidence reference");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await SubjectLockAsync(request.SubjectType, request.SubjectId, ct);
        var subject = await SubjectAsync(request.SubjectType, request.SubjectId, ct);
        if (subject.KnownCustomerType.HasValue && subject.KnownCustomerType != request.CustomerType)
            throw new InvalidOperationException("The classification does not match the persisted financial subject.");
        var row = await db.ComplianceDailyLimitSubjectAssignments.FromSqlInterpolated(
            $"SELECT * FROM \"ComplianceDailyLimitSubjectAssignments\" WHERE \"SubjectType\"={(int)request.SubjectType} AND \"SubjectId\"={request.SubjectId} FOR UPDATE")
            .IgnoreQueryFilters().SingleOrDefaultAsync(ct);
        if (row is not null)
        {
            await db.Entry(row).ReloadAsync(ct);
            AdminDailyLimitRules.Revision(request.ExpectedRevision, row.Revision);
            if (row.IsDeleted || row.TenantBusinessProfileId != subject.TenantBusinessProfileId)
                throw new InvalidOperationException("Retained or changed subject relationships require reconciliation.");
            if ((row.JurisdictionId != request.JurisdictionId || row.CustomerType != request.CustomerType) &&
                await db.ComplianceDailyLimitUsages.IgnoreQueryFilters().AnyAsync(x => x.SubjectType == request.SubjectType && x.SubjectId == request.SubjectId, ct))
                throw new InvalidOperationException("A subject with usage history cannot change jurisdiction or classification through this form.");
        }
        else
        {
            if (request.ExpectedRevision != 0) throw new DbUpdateConcurrencyException("Refresh this subject's assignment before saving.");
            if (await db.ComplianceDailyLimitUsages.IgnoreQueryFilters().AnyAsync(x => x.SubjectType == request.SubjectType && x.SubjectId == request.SubjectId, ct))
                throw new InvalidOperationException("This subject has usage without an assignment. Reconcile its retained history before assigning it.");
        }
        var jurisdiction = await db.ComplianceJurisdictions.FromSqlInterpolated(
            $"SELECT * FROM \"ComplianceJurisdictions\" WHERE \"Id\"={request.JurisdictionId} FOR SHARE")
            .AsNoTracking().SingleOrDefaultAsync(x => !x.IsDeleted, ct)
            ?? throw new InvalidOperationException("Jurisdiction not found.");
        if (request.IsActive && !jurisdiction.IsActive) throw new InvalidOperationException("An active assignment requires an active jurisdiction.");
        var before = row is null ? null : new { row.CustomerType, row.JurisdictionId, row.IsActive, row.Revision, row.EvidenceReference };
        var created = row is null;
        row ??= new() { SubjectType = subject.SubjectType, SubjectId = subject.SubjectId,
            TenantBusinessProfileId = subject.TenantBusinessProfileId, CreatedByUserId = actorId };
        row.CustomerType = request.CustomerType; row.JurisdictionId = jurisdiction.Id; row.IsActive = request.IsActive;
        row.AssignedByUserId = actorId; row.AssignedAtUtc = Now; row.AssignmentReason = reason; row.EvidenceReference = evidence;
        row.LastUpdatedAt = Now; row.LastUpdatedByUserId = actorId;
        if (created) db.ComplianceDailyLimitSubjectAssignments.Add(row); else row.Revision++;
        Stage(actorId, "DAILY_LIMIT_SUBJECT_ASSIGNED", nameof(ComplianceDailyLimitSubjectAssignment), row.Id,
            before, new { row.SubjectType, row.SubjectId, row.TenantBusinessProfileId, row.CustomerType,
                row.JurisdictionId, row.IsActive, row.Revision }, new { Reason = reason, EvidenceReference = evidence });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return new(row.Id, row.SubjectType, row.SubjectId, row.TenantBusinessProfileId, row.CustomerType,
            row.JurisdictionId, jurisdiction.Name, row.IsActive, row.Revision, row.AssignmentReason,
            row.EvidenceReference, row.AssignedAtUtc, row.AssignedByUserId);
    }

    public async Task<PagedResult<AdminDailyUsageDto>> GetUsageAsync(ComplianceDailyLimitSubjectType type, Guid subjectId,
        int page, int pageSize, CancellationToken ct = default)
    {
        AdminDailyLimitRules.Subject(type, subjectId); Page(page);
        var query = from u in db.ComplianceDailyLimitUsages.IgnoreQueryFilters().AsNoTracking()
                    join p in db.ComplianceDailyLimitPolicyVersions.IgnoreQueryFilters().AsNoTracking() on u.OpeningPolicyVersionId equals p.Id
                    where u.SubjectType == type && u.SubjectId == subjectId
                    orderby u.UsageDate descending, u.Id
                    select new { Usage = u, p.DailyLimit, Review = db.ComplianceDailyLimitReservations.IgnoreQueryFilters()
                        .Any(r => r.UsageId == u.Id && r.RequiresOperationalReview) };
        var result = await query.PaginateAsync(page, pageSize, ct);
        return new() { Meta = result.Meta, Items = result.Items.Select(x => new AdminDailyUsageDto(x.Usage.Id,
            x.Usage.UsageDate, x.Usage.TimeZoneId, x.Usage.WindowStartUtc, x.Usage.WindowEndUtc,
            x.Usage.ReferenceCurrencyCode, AdminDailyLimitRules.Money(x.DailyLimit),
            AdminDailyLimitRules.Money(x.Usage.ReservedAmount), AdminDailyLimitRules.Money(x.Usage.ConsumedAmount),
            AdminDailyLimitRules.Money(ComplianceDailyLimitMath.Remaining(x.DailyLimit, x.Usage.ConsumedAmount, x.Usage.ReservedAmount)), x.Review)).ToList() };
    }

    public async Task<PagedResult<AdminDailyReviewDto>> GetReviewsAsync(bool unresolvedOnly, int page, int pageSize, CancellationToken ct = default)
    {
        Page(page);
        var result = await ReviewQuery().Where(x => !unresolvedOnly || x.Receipt.RequiresOperationalReview)
            .OrderByDescending(x => x.Receipt.LateConsumedAtUtc).ThenBy(x => x.Receipt.Id).PaginateAsync(page, pageSize, ct);
        return new() { Meta = result.Meta, Items = result.Items.Select(Review).ToList() };
    }

    public async Task<AdminDailyReviewDto> ResolveReviewAsync(Guid actorId, Guid receiptId,
        ResolveDailyReviewRequest request, CancellationToken ct = default)
    {
        Actor(actorId); var reason = AdminDailyLimitRules.Text(request.Reason, 500, "Resolution reason");
        var evidence = AdminDailyLimitRules.Text(request.EvidenceReference, 200, "Financial review evidence reference");
        if (!request.FinancialReviewCompleted) throw new InvalidOperationException("Complete the financial review before resolving this flag.");
        var snapshot = await db.ComplianceDailyLimitReservations.IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == receiptId, ct) ?? throw new InvalidOperationException("Review receipt not found.");
        var usage = await db.ComplianceDailyLimitUsages.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == snapshot.UsageId, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await SubjectLockAsync(usage.SubjectType, usage.SubjectId, ct);
        await LockAsync($"ComplianceDailyLimit:Operation:{(int)snapshot.OperationType}:{snapshot.OperationId:N}", ct);
        var row = await db.ComplianceDailyLimitReservations.FromSqlInterpolated(
            $"SELECT * FROM \"ComplianceDailyLimitReservations\" WHERE \"Id\"={receiptId} FOR UPDATE")
            .IgnoreQueryFilters().SingleAsync(ct);
        await db.Entry(row).ReloadAsync(ct); AdminDailyLimitRules.Revision(request.ExpectedRevision, row.Revision);
        if (row.UsageId != snapshot.UsageId || row.OperationId != snapshot.OperationId || row.OperationType != snapshot.OperationType ||
            !row.RequiresOperationalReview || row.LateConsumedAtUtc is null || row.Status != ComplianceDailyLimitReservationStatus.Released)
            throw new InvalidOperationException("This receipt does not have an unresolved late-execution review.");
        if (await db.ComplianceDailyLimitReservations.IgnoreQueryFilters().AnyAsync(x => x.OperationType == row.OperationType &&
                x.OperationId == row.OperationId && x.Status == ComplianceDailyLimitReservationStatus.Reserved, ct))
            throw new InvalidOperationException("The operation still has reserved capacity. Reconcile or close its open attempt first.");
        var payoutIds = db.Payouts.IgnoreQueryFilters().Where(x =>
            row.OperationType == ComplianceDailyLimitOperationType.Transfer && x.TransferId == row.OperationId ||
            row.OperationType == ComplianceDailyLimitOperationType.EmbeddedPayout && x.Id == row.OperationId ||
            row.OperationType == ComplianceDailyLimitOperationType.FiatWithdrawal && x.RelatedEntityType == nameof(FiatWalletWithdrawal) && x.RelatedEntityId == row.OperationId)
            .Select(x => x.Id);
        if (await db.PayoutAttempts.IgnoreQueryFilters().AnyAsync(x => payoutIds.Contains(x.PayoutId) && x.Status == ProviderRequestStatus.Pending, ct))
            throw new InvalidOperationException("The operation has an unconfirmed provider attempt. Reconcile it before resolving this review.");
        row.RequiresOperationalReview = false; row.OperationalReviewResolvedAtUtc = Now;
        row.OperationalReviewResolvedByUserId = actorId; row.OperationalReviewResolutionReason = reason;
        row.Revision++; row.LastUpdatedAt = Now; row.LastUpdatedByUserId = actorId;
        Stage(actorId, "DAILY_LIMIT_LATE_EXECUTION_REVIEW_RESOLVED", nameof(ComplianceDailyLimitReservation), row.Id,
            new { RequiresOperationalReview = true, Revision = request.ExpectedRevision },
            new { row.RequiresOperationalReview, row.Revision, row.OperationalReviewResolvedAtUtc },
            new { Reason = reason, EvidenceReference = evidence, UsageId = row.UsageId, row.OperationId, row.OperationType,
                ConsumedUsagePreserved = true, FinancialReviewCompleted = true });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return Review(await ReviewQuery().SingleAsync(x => x.Receipt.Id == row.Id, ct));
    }

    public async Task<PagedResult<AdminVerificationProgressDto>> GetVerificationProgressAsync(bool owners,
        int page, int pageSize, CancellationToken ct = default)
    {
        Page(page);
        if (owners)
            return await (from a in db.BusinessOwnerSignaAttempts.AsNoTracking()
                          join b in db.BusinessProfiles.AsNoTracking() on a.BusinessProfileId equals b.Id
                          join o in db.BusinessBeneficialOwners.AsNoTracking() on a.BusinessBeneficialOwnerId equals o.Id
                          where !a.IsDeleted && a.IsCurrent && !b.IsDeleted && !o.IsDeleted && o.BusinessKybApplicationId == a.BusinessKybApplicationId
                          orderby a.CreatedAt descending, a.Id
                          select new AdminVerificationProgressDto(a.Id, a.BusinessKybApplicationId, a.BusinessProfileId,
                              a.BusinessBeneficialOwnerId, b.BusinessName + " / " + o.FirstName + " " + o.LastName, a.CoordinationStatus.ToString(),
                              a.SessionStatus.HasValue ? a.SessionStatus.Value.ToString() : null, null,
                              a.VerifiedAtUtc != null && a.CoordinationStatus == BusinessOwnerSignaCoordinationStatus.Verified && a.SessionStatus == SignaVerificationSessionStatus.Approved, a.Revision, a.LastReconciledAtUtc, a.CompletedAtUtc))
                .PaginateAsync(page, pageSize, ct);
        return await (from a in db.SignaVerificationAttempts.AsNoTracking()
                      join c in db.CustomerProfiles.AsNoTracking() on a.CustomerProfileId equals c.Id
                      where !a.IsDeleted && a.IsCurrent && !c.IsDeleted
                      orderby a.CreatedAt descending, a.Id
                      select new AdminVerificationProgressDto(a.Id, a.KycApplicationId, a.CustomerProfileId, null,
                          c.FirstName + " " + c.LastName, a.SessionStatus.ToString(), a.SessionStatus.ToString(),
                          a.AssociationStatus.ToString(), c.KycStatus == KycStatus.Approved && a.SessionStatus == SignaVerificationSessionStatus.Approved &&
                          (a.AssociationStatus == SignaCustomerAssociationStatus.Linked || a.AssociationStatus == SignaCustomerAssociationStatus.AlreadyVerified), a.Revision,
                          a.LastReconciledAtUtc, a.CompletedAtUtc)).PaginateAsync(page, pageSize, ct);
    }

    private sealed class ReviewRow
    {
        public ComplianceDailyLimitReservation Receipt { get; set; } = null!;
        public ComplianceDailyLimitUsage Usage { get; set; } = null!;
    }
    private IQueryable<ReviewRow> ReviewQuery() =>
        from r in db.ComplianceDailyLimitReservations.IgnoreQueryFilters().AsNoTracking()
        join u in db.ComplianceDailyLimitUsages.IgnoreQueryFilters().AsNoTracking() on r.UsageId equals u.Id
        where r.LateConsumedAtUtc != null
        select new ReviewRow { Receipt = r, Usage = u };
    private static AdminDailyReviewDto Review(ReviewRow x)
    {
        var r = x.Receipt; var u = x.Usage;
        return new(r.Id, r.Revision, u.SubjectType, u.SubjectId, u.TenantBusinessProfileId,
            r.OperationType, r.OperationId, r.AttemptNumber, u.UsageDate, r.ReferenceCurrencyCode,
            AdminDailyLimitRules.Money(r.ReferenceAmount), r.ReleasedAtUtc, r.LateConsumedAtUtc, r.RequiresOperationalReview,
            r.OperationalReviewResolvedAtUtc, r.OperationalReviewResolvedByUserId, r.OperationalReviewResolutionReason);
    }

    private async Task<DailyLimitSubjectOption> SubjectAsync(ComplianceDailyLimitSubjectType type, Guid id, CancellationToken ct)
    {
        if (type == ComplianceDailyLimitSubjectType.CustomerProfile)
            return await db.CustomerProfiles.AsNoTracking().Where(x => x.Id == id && !x.IsDeleted && x.CustomerType == CustomerType.Individual)
                .Select(x => new DailyLimitSubjectOption(type, x.Id, null, x.FirstName + " " + x.LastName, x.CountryCode, CustomerType.Individual))
                .SingleOrDefaultAsync(ct) ?? throw new InvalidOperationException("Individual profile not found.");
        if (type == ComplianceDailyLimitSubjectType.BusinessProfile)
            return await db.BusinessProfiles.AsNoTracking().Where(x => x.Id == id && !x.IsDeleted)
                .Select(x => new DailyLimitSubjectOption(type, x.Id, x.Id, x.BusinessName, x.CountryCode, CustomerType.Business))
                .SingleOrDefaultAsync(ct) ?? throw new InvalidOperationException("Company profile not found.");
        return await db.BusinessCustomers.AsNoTracking().Where(x => x.Id == id && !x.IsDeleted && db.BusinessProfiles.Any(b => b.Id == x.BusinessProfileId && !b.IsDeleted))
            .Select(x => new DailyLimitSubjectOption(type, x.Id, x.BusinessProfileId, x.DisplayName, x.CountryCode, null))
            .SingleOrDefaultAsync(ct) ?? throw new InvalidOperationException("Embedded customer not found.");
    }

    private async Task<ComplianceJurisdiction> JurisdictionForUpdateAsync(Guid id, CancellationToken ct)
    {
        if (id == Guid.Empty) throw new InvalidOperationException("Choose a jurisdiction.");
        var row = await db.ComplianceJurisdictions.FromSqlInterpolated(
            $"SELECT * FROM \"ComplianceJurisdictions\" WHERE \"Id\"={id} FOR UPDATE")
            .SingleOrDefaultAsync(x => !x.IsDeleted, ct) ?? throw new InvalidOperationException("Jurisdiction not found.");
        await db.Entry(row).ReloadAsync(ct); return row;
    }
    private async Task<bool> JurisdictionIdentityLockedAsync(Guid id, CancellationToken ct)
    {
        if (await db.ComplianceDailyLimitPolicyVersions.IgnoreQueryFilters().AnyAsync(x => x.JurisdictionId == id && x.PublishedAtUtc != null, ct)) return true;
        if (await db.ComplianceDailyLimitSubjectAssignments.IgnoreQueryFilters().AnyAsync(x => x.JurisdictionId == id, ct)) return true;
        return await db.ComplianceDailyLimitUsages.IgnoreQueryFilters().AnyAsync(x => x.JurisdictionId == id, ct);
    }
    private Task SubjectLockAsync(ComplianceDailyLimitSubjectType type, Guid id, CancellationToken ct) =>
        LockAsync($"ComplianceDailyLimit:Subject:{(int)type}:{id:N}", ct);
    private async Task LockAsync(string key, CancellationToken ct) =>
        _ = await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key},0))", ct);
    private void Stage(Guid actor, string action, string entity, Guid id, object? before, object after, object metadata) =>
        audit.Stage(new AuditRecordRequest(action, "Compliance", entity, id.ToString("D"), before, after, metadata, actor));
    private static void Actor(Guid id) { if (id == Guid.Empty) throw new UnauthorizedAccessException("An authenticated operator is required."); }
    private static void Page(int page) { if (page is < 1 or > 1000000) throw new InvalidOperationException("Choose a valid page."); }
    private static AdminDailyPolicyDto Policy(ComplianceDailyLimitPolicyVersion row, string name) => new(row.Id,
        row.JurisdictionId, name, row.CustomerType, row.Version, row.ReferenceCurrencyCode,
        AdminDailyLimitRules.Money(row.DailyLimit), row.TimeZoneId, row.EffectiveFromUtc, row.Status, row.PublishedAtUtc, row.Revision);
}
