using System.Text.Json;
using KorridorX.Configuration;
using KorridorX.Data;
using KorridorX.Exceptions;
using KorridorX.Models.Audit;
using KorridorX.Models.Compliance;
using KorridorX.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace KorridorX.Services.Compliance;

// All financial mutations use the caller's PostgreSQL transaction. This service
// neither saves unrelated tracked changes nor starts/commits a transaction.
public sealed class ComplianceDailyLimitService(
    AppDbContext db,
    IOptions<ComplianceDailyLimitOptions> options,
    IComplianceDailyLimitValuationProvider valuations,
    IComplianceGateService complianceGate,
    IOutboundFundsRestrictionService outboundRestrictions,
    TimeProvider clock) : IComplianceDailyLimitService
{
    public bool IsEnabled => options.Value.IsEnabled;

    public Task<ComplianceDailyLimitPreparation?> PrepareAsync(ComplianceDailyLimitSubjectKey subject,
        ComplianceDailyLimitOperationType operationType, Guid operationId, string sourceCurrencyCode,
        decimal sourcePrincipal, CancellationToken ct = default) =>
        PrepareCoreAsync(subject, operationType, operationId, null, sourceCurrencyCode, sourcePrincipal, ct);

    public Task<ComplianceDailyLimitPreparation?> PrepareRetryAsync(ComplianceDailyLimitSubjectKey subject,
        ComplianceDailyLimitOperationType operationType, Guid operationId, Guid expectedReleasedReservationId,
        string sourceCurrencyCode, decimal sourcePrincipal, CancellationToken ct = default)
    {
        if (expectedReleasedReservationId == Guid.Empty) throw Invalid("DAILY_LIMIT_RETRY_BINDING_REQUIRED");
        return PrepareCoreAsync(subject, operationType, operationId, expectedReleasedReservationId,
            sourceCurrencyCode, sourcePrincipal, ct);
    }

    private async Task<ComplianceDailyLimitPreparation?> PrepareCoreAsync(ComplianceDailyLimitSubjectKey subject,
        ComplianceDailyLimitOperationType type, Guid operationId, Guid? releasedId, string currency,
        decimal principal, CancellationToken ct)
    {
        if (!IsEnabled) return null;
        if (db.Database.CurrentTransaction is not null) throw Invalid("DAILY_LIMIT_PREPARATION_REQUIRES_NO_TRANSACTION");
        ValidateInput(subject, type, operationId, currency, principal);
        await FiatAsync(currency, ct);
        var assignment = await AssignmentAsync(subject, false, ct);
        await EligibleAsync(subject, assignment, ct);
        await NoReviewAsync(subject, ct);
        var history = await OperationHistoryAsync(type, operationId, ct);
        if (history.Count > 0)
        {
            await ValidateOperationHistoryAsync(history, subject, currency, principal, releasedId, ct);
            var active = history.SingleOrDefault(x => x.Status != ComplianceDailyLimitReservationStatus.Released);
            if (active is not null)
            {
                var usage = await UsageAsync(active.UsageId, ct);
                await AssignedUsageAsync(usage, subject, assignment, false, ct);
                var policy = await PolicyAsync(active.PolicyVersionId, false, ct);
                return new(subject, type, operationId, currency, principal, assignment.Id, assignment.Revision,
                    policy.Id, policy.Revision, Window(usage), Valuation(active), active.Id);
            }
        }
        else if (releasedId.HasValue) throw Invalid("DAILY_LIMIT_RELEASED_ATTEMPT_NOT_FOUND");

        var context = await ContextAsync(subject, assignment, Now(), false, ct);
        var valuation = await valuations.GetAsync(currency, context.Policy.ReferenceCurrencyCode, Now(), ct);
        var now = Now();
        await valuations.ValidateAsync(valuation, now, ct);
        ValidateValuation(valuation, currency, context.Policy.ReferenceCurrencyCode, principal, now);
        if (now < context.Window.WindowStartUtc || now >= context.Window.WindowEndUtc)
            throw Invalid("DAILY_LIMIT_DAY_CHANGED_RETRY");
        return new(subject, type, operationId, currency, principal, assignment.Id, assignment.Revision,
            context.Policy.Id, context.Policy.Revision, context.Window, valuation, null, releasedId);
    }

    public async Task<ComplianceDailyLimitReservationReceipt?> ReserveAsync(ComplianceDailyLimitPreparation? preparation,
        Guid? actorId = null, CancellationToken ct = default)
    {
        if (!IsEnabled) return null;
        if (preparation is null) throw Invalid("DAILY_LIMIT_PREPARATION_REQUIRED");
        RequireTransaction();
        var p = preparation;
        ValidateInput(p.Subject, p.OperationType, p.OperationId, p.SourceCurrencyCode, p.SourcePrincipal);
        await SubjectLockAsync(p.Subject, ct);
        await OperationLockAsync(p.OperationType, p.OperationId, ct);
        var assignment = await AssignmentAsync(p.Subject, true, ct);
        await FiatAsync(p.SourceCurrencyCode, ct);
        if (assignment.Id != p.AssignmentId || assignment.Revision != p.AssignmentRevision)
            throw Invalid("DAILY_LIMIT_ASSIGNMENT_CHANGED_RETRY");
        await EligibleAsync(p.Subject, assignment, ct);
        await NoReviewAsync(p.Subject, ct);
        var history = await OperationHistoryAsync(p.OperationType, p.OperationId, ct);
        if (history.Count > 0)
        {
            await ValidateOperationHistoryAsync(history, p.Subject, p.SourceCurrencyCode, p.SourcePrincipal,
                p.ExpectedReleasedReservationId, ct);
            var active = history.SingleOrDefault(x => x.Status != ComplianceDailyLimitReservationStatus.Released);
            if (active is not null)
            {
                if (p.ExistingReservationId != active.Id) throw Invalid("DAILY_LIMIT_OPERATION_CHANGED_RETRY");
                var existingUsage = await UsageAsync(active.UsageId, ct);
                await AssignedUsageAsync(existingUsage, p.Subject, assignment, true, ct);
                return Receipt(active, existingUsage);
            }
        }
        else if (p.ExistingReservationId.HasValue || p.ExpectedReleasedReservationId.HasValue)
            throw Invalid("DAILY_LIMIT_OPERATION_CHANGED_RETRY");
        if (p.ExistingReservationId.HasValue) throw Invalid("DAILY_LIMIT_RELEASED_OPERATION_REQUIRES_EXPLICIT_RETRY");

        var now = Now();
        var context = await ContextAsync(p.Subject, assignment, now, true, ct);
        if (context.Policy.Id != p.PolicyVersionId || context.Policy.Revision != p.PolicyRevision || context.Window != p.Window)
            throw Invalid("DAILY_LIMIT_POLICY_OR_DAY_CHANGED_RETRY");
        await valuations.ValidateAsync(p.Valuation, now, ct);
        var amount = ValidateValuation(p.Valuation, p.SourceCurrencyCode,
            context.Policy.ReferenceCurrencyCode, p.SourcePrincipal, now);
        var usageId = Guid.NewGuid();
        var subjectType = (int)p.Subject.SubjectType;
        var customerType = (int)assignment.CustomerType;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ComplianceDailyLimitUsages"
              ("Id","SubjectType","SubjectId","TenantBusinessProfileId","CustomerType","UsageDate",
               "WindowStartUtc","WindowEndUtc","JurisdictionId","TimeZoneId","ReferenceCurrencyCode",
               "OpeningPolicyVersionId","ReservedAmount","ConsumedAmount","Revision","CreatedAt","IsDeleted","CreatedByUserId")
            VALUES ({usageId},{subjectType},{p.Subject.SubjectId},{p.Subject.TenantBusinessProfileId},{customerType},
               {context.Window.UsageDate},{context.Window.WindowStartUtc},{context.Window.WindowEndUtc},{assignment.JurisdictionId},
               {context.Window.TimeZoneId},{context.Policy.ReferenceCurrencyCode},{context.Policy.Id},0,0,1,{now},FALSE,{actorId})
            ON CONFLICT ("SubjectType","SubjectId","UsageDate") DO NOTHING
            """, ct);
        var usage = await db.ComplianceDailyLimitUsages.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.SubjectType == p.Subject.SubjectType && x.SubjectId == p.Subject.SubjectId &&
                x.UsageDate == context.Window.UsageDate, ct);
        ValidateUsage(usage, p.Subject, assignment, context.Policy, context.Window);
        var updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "ComplianceDailyLimitUsages"
            SET "ReservedAmount"="ReservedAmount"+{amount},"Revision"="Revision"+1,
                "LastUpdatedAt"={now},"LastUpdatedByUserId"={actorId}
            WHERE "Id"={usage.Id} AND NOT "IsDeleted"
              AND "ReservedAmount"+"ConsumedAmount"+{amount}<={context.Policy.DailyLimit}
            """, ct);
        if (updated != 1) throw Invalid("DAILY_LIMIT_EXCEEDED");
        var id = Guid.NewGuid();
        var attempt = history.Count == 0 ? 1 : checked(history.Max(x => x.AttemptNumber) + 1);
        var operationType = (int)p.OperationType;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ComplianceDailyLimitReservations"
              ("Id","UsageId","PolicyVersionId","OperationType","OperationId","AttemptNumber",
               "SourceCurrencyCode","SourcePrincipal","ReferenceCurrencyCode","ReferenceAmount","FxRate",
               "FxRateObservationId","FxObservedAtUtc","FxRateSource","AcceptedAtUtc","Status","Revision",
               "RequiresOperationalReview","CreatedAt","IsDeleted","CreatedByUserId")
            VALUES ({id},{usage.Id},{context.Policy.Id},{operationType},{p.OperationId},{attempt},
               {p.SourceCurrencyCode},{p.SourcePrincipal},{p.Valuation.ReferenceCurrencyCode},{amount},{p.Valuation.Rate},
               {p.Valuation.ObservationId},{p.Valuation.ObservedAtUtc},{p.Valuation.RateSource},{now},1,1,FALSE,{now},FALSE,{actorId})
            """, ct);
        return Receipt(await ReservationAsync(id, ct), usage);
    }

    public async Task<ComplianceDailyLimitReservationReceipt?> EnsureReservedAsync(ComplianceDailyLimitOperationType operationType,
        Guid operationId, ComplianceDailyLimitSubjectKey subject, string sourceCurrencyCode,
        decimal sourcePrincipal, CancellationToken ct = default)
    {
        if (!IsEnabled && !await db.ComplianceDailyLimitReservations.IgnoreQueryFilters().AsNoTracking()
                .AnyAsync(x => x.OperationType == operationType && x.OperationId == operationId, ct)) return null;
        RequireTransaction();
        ValidateInput(subject, operationType, operationId, sourceCurrencyCode, sourcePrincipal);
        await SubjectLockAsync(subject, ct);
        await OperationLockAsync(operationType, operationId, ct);
        var assignment = await AssignmentAsync(subject, true, ct);
        await FiatAsync(sourceCurrencyCode, ct);
        await EligibleAsync(subject, assignment, ct);
        await NoReviewAsync(subject, ct);
        var history = await OperationHistoryAsync(operationType, operationId, ct);
        var reservation = history.SingleOrDefault(x => x.Status == ComplianceDailyLimitReservationStatus.Reserved)
            ?? throw Invalid("DAILY_LIMIT_RESERVATION_REQUIRED");
        await ValidateOperationHistoryAsync(history, subject, sourceCurrencyCode, sourcePrincipal, null, ct);
        var usage = await UsageAsync(reservation.UsageId, ct);
        await AssignedUsageAsync(usage, subject, assignment, true, ct);
        return Receipt(reservation, usage);
    }

    // Only for caller-proven cancellation before provider dispatch. This lookup
    // deliberately permits release after verification/assignment was revoked.
    public async Task<ComplianceDailyLimitReservationReceipt?> FindReservationAsync(
        ComplianceDailyLimitOperationType operationType, Guid operationId, ComplianceDailyLimitSubjectKey subject,
        string sourceCurrencyCode, decimal sourcePrincipal, CancellationToken ct = default)
    {
        RequireTransaction();
        ValidateInput(subject, operationType, operationId, sourceCurrencyCode, sourcePrincipal);
        await SubjectLockAsync(subject, ct);
        await OperationLockAsync(operationType, operationId, ct);
        var history = await OperationHistoryAsync(operationType, operationId, ct);
        if (history.Count == 0) return null;
        foreach (var r in history)
            if (!SameSubject(await UsageAsync(r.UsageId, ct), subject) || r.SourceCurrencyCode != sourceCurrencyCode ||
                r.SourcePrincipal != sourcePrincipal)
                throw Invalid("DAILY_LIMIT_OPERATION_FACTS_CHANGED");
        var active = history.Where(x => x.Status != ComplianceDailyLimitReservationStatus.Released).ToList();
        if (active.Count > 1) throw Invalid("DAILY_LIMIT_OPERATION_HISTORY_REQUIRES_REVIEW");
        var selected = active.SingleOrDefault() ?? history[0];
        return Receipt(selected, await UsageAsync(selected.UsageId, ct));
    }

    public async Task<ComplianceDailyLimitConsumptionResult> ConsumeAsync(Guid reservationId,
        Guid? actorId = null, CancellationToken ct = default)
    {
        RequireTransaction();
        var (r, usage) = await LockedReceiptAsync(reservationId, ct);
        if (r.Status == ComplianceDailyLimitReservationStatus.Consumed || r.LateConsumedAtUtc.HasValue)
            return new(Receipt(r, usage), r.RequiresOperationalReview, false);
        var now = Now();
        if (now < r.AcceptedAtUtc || r.ReleasedAtUtc.HasValue && now < r.ReleasedAtUtc.Value)
            throw Invalid("DAILY_LIMIT_CLOCK_REQUIRES_REVIEW");
        var late = r.Status == ComplianceDailyLimitReservationStatus.Released;
        var deltaReserved = late ? 0m : r.ReferenceAmount;
        var updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "ComplianceDailyLimitUsages"
            SET "ReservedAmount"="ReservedAmount"-{deltaReserved},"ConsumedAmount"="ConsumedAmount"+{r.ReferenceAmount},
                "Revision"="Revision"+1,"LastUpdatedAt"={now},"LastUpdatedByUserId"={actorId}
            WHERE "Id"={usage.Id} AND "ReservedAmount">={deltaReserved}
            """, ct);
        if (updated != 1) throw Invalid("DAILY_LIMIT_COUNTER_REQUIRES_REVIEW");
        if (late)
        {
            updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ComplianceDailyLimitReservations"
                SET "LateConsumedAtUtc"={now},"RequiresOperationalReview"=TRUE,"Revision"="Revision"+1,
                    "LastUpdatedAt"={now},"LastUpdatedByUserId"={actorId}
                WHERE "Id"={r.Id} AND "Status"=3 AND "LateConsumedAtUtc" IS NULL AND "Revision"={r.Revision}
                """, ct);
            db.AuditLogs.Add(new AuditLog
            {
                UserId = actorId, Category = "Compliance", Action = "DAILY_LIMIT_LATE_SUCCESS_RESTORED",
                EntityName = nameof(ComplianceDailyLimitReservation), EntityId = r.Id.ToString("D"),
                MetadataJson = JsonSerializer.Serialize(new { r.OperationType, r.OperationId, r.AttemptNumber,
                    r.UsageId, usage.UsageDate, r.ReferenceAmount, r.ReferenceCurrencyCode }), OccurredAt = now
            });
        }
        else
            updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ComplianceDailyLimitReservations"
                SET "Status"=2,"ConsumedAtUtc"={now},"Revision"="Revision"+1,
                    "LastUpdatedAt"={now},"LastUpdatedByUserId"={actorId}
                WHERE "Id"={r.Id} AND "Status"=1 AND "Revision"={r.Revision}
                """, ct);
        if (updated != 1) throw Invalid("DAILY_LIMIT_RESERVATION_CHANGED_RETRY");
        return new(Receipt(await ReservationAsync(r.Id, ct), usage), late || r.RequiresOperationalReview, late);
    }

    public async Task ReleaseAsync(Guid reservationId, string reason, Guid? actorId = null, CancellationToken ct = default)
    {
        RequireTransaction();
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 1000) throw Invalid("DAILY_LIMIT_RELEASE_REASON_REQUIRED");
        var (r, usage) = await LockedReceiptAsync(reservationId, ct);
        if (r.Status != ComplianceDailyLimitReservationStatus.Reserved) return;
        var now = Now();
        if (now < r.AcceptedAtUtc) throw Invalid("DAILY_LIMIT_CLOCK_REQUIRES_REVIEW");
        var updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "ComplianceDailyLimitUsages"
            SET "ReservedAmount"="ReservedAmount"-{r.ReferenceAmount},"Revision"="Revision"+1,
                "LastUpdatedAt"={now},"LastUpdatedByUserId"={actorId}
            WHERE "Id"={usage.Id} AND "ReservedAmount">={r.ReferenceAmount}
            """, ct);
        if (updated != 1) throw Invalid("DAILY_LIMIT_COUNTER_REQUIRES_REVIEW");
        updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "ComplianceDailyLimitReservations"
            SET "Status"=3,"ReleasedAtUtc"={now},"ReleaseReason"={reason.Trim()},"Revision"="Revision"+1,
                "LastUpdatedAt"={now},"LastUpdatedByUserId"={actorId}
            WHERE "Id"={r.Id} AND "Status"=1 AND "Revision"={r.Revision}
            """, ct);
        if (updated != 1) throw Invalid("DAILY_LIMIT_RESERVATION_CHANGED_RETRY");
    }

    private async Task<ComplianceDailyLimitSubjectAssignment> AssignmentAsync(ComplianceDailyLimitSubjectKey subject,
        bool locked, CancellationToken ct)
    {
        var query = locked
            ? db.ComplianceDailyLimitSubjectAssignments.FromSqlInterpolated($"SELECT * FROM \"ComplianceDailyLimitSubjectAssignments\" WHERE \"SubjectType\"={(int)subject.SubjectType} AND \"SubjectId\"={subject.SubjectId} FOR SHARE")
            : db.ComplianceDailyLimitSubjectAssignments;
        var assignment = await query.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x =>
            x.SubjectType == subject.SubjectType && x.SubjectId == subject.SubjectId, ct)
            ?? throw Invalid("DAILY_LIMIT_ASSIGNMENT_REQUIRED");
        if (assignment.IsDeleted || !assignment.IsActive || assignment.TenantBusinessProfileId != subject.TenantBusinessProfileId ||
            !assignment.AssignedAtUtc.HasValue || !assignment.AssignedByUserId.HasValue || assignment.AssignedByUserId == Guid.Empty ||
            assignment.AssignedAtUtc > Now() ||
            string.IsNullOrWhiteSpace(assignment.AssignmentReason) || string.IsNullOrWhiteSpace(assignment.EvidenceReference) ||
            assignment.CustomerType is not (CustomerType.Individual or CustomerType.Business) ||
            subject.SubjectType == ComplianceDailyLimitSubjectType.CustomerProfile && assignment.CustomerType != CustomerType.Individual ||
            subject.SubjectType == ComplianceDailyLimitSubjectType.BusinessProfile && assignment.CustomerType != CustomerType.Business)
            throw Invalid("DAILY_LIMIT_ASSIGNMENT_REQUIRES_REVIEW");
        return assignment;
    }

    private async Task EligibleAsync(ComplianceDailyLimitSubjectKey subject, ComplianceDailyLimitSubjectAssignment assignment, CancellationToken ct)
    {
        if (subject.SubjectType == ComplianceDailyLimitSubjectType.CustomerProfile)
        {
            var userId = await db.CustomerProfiles.AsNoTracking().Where(x => x.Id == subject.SubjectId && !x.IsDeleted)
                .Select(x => (Guid?)x.UserId).SingleOrDefaultAsync(ct)
                ?? throw Invalid("DAILY_LIMIT_CUSTOMER_SUBJECT_REQUIRED");
            await outboundRestrictions.EnsureUserOutboundAllowedAsync(userId, "daily_limit_acceptance", ct);
            await complianceGate.EnsureCanInitiateMoneyMovementAsync(subject.SubjectId, ProviderCode.Blaaiz, ct);
            var mappings = await db.ProviderCustomers.AsNoTracking().Where(x => x.CustomerProfileId == subject.SubjectId &&
                x.BusinessProfileId == null && x.BusinessCustomerId == null &&
                x.ProviderCode == ProviderCode.Blaaiz && !x.IsDeleted).ToListAsync(ct);
            if (mappings.Count != 1 || string.IsNullOrWhiteSpace(mappings[0].ProviderCustomerId) ||
                !string.Equals(mappings[0].ProviderStatus, "VERIFIED", StringComparison.OrdinalIgnoreCase))
                throw Invalid("DAILY_LIMIT_CUSTOMER_VERIFICATION_REQUIRED");
        }
        else if (subject.SubjectType == ComplianceDailyLimitSubjectType.BusinessProfile)
        {
            await outboundRestrictions.EnsureBusinessOutboundAllowedAsync(subject.SubjectId, "daily_limit_acceptance", ct);
            await complianceGate.EnsureBusinessCanInitiateMoneyMovementAsync(subject.SubjectId, ProviderCode.Blaaiz, ct);
            var mappings = await db.ProviderCustomers.AsNoTracking().Where(x => x.BusinessProfileId == subject.SubjectId &&
                x.CustomerProfileId == null && x.BusinessCustomerId == null &&
                x.ProviderCode == ProviderCode.Blaaiz && !x.IsDeleted).ToListAsync(ct);
            if (mappings.Count != 1 || string.IsNullOrWhiteSpace(mappings[0].ProviderCustomerId) ||
                !string.Equals(mappings[0].ProviderStatus, "VERIFIED", StringComparison.OrdinalIgnoreCase))
                throw Invalid("DAILY_LIMIT_BUSINESS_VERIFICATION_REQUIRED");
        }
        else
        {
            var embedded = await db.BusinessCustomers.AsNoTracking().SingleOrDefaultAsync(x =>
                x.Id == subject.SubjectId && x.BusinessProfileId == subject.TenantBusinessProfileId &&
                !x.IsDeleted && x.Status == BusinessCustomerStatus.Active, ct)
                ?? throw Invalid("DAILY_LIMIT_EMBEDDED_SUBJECT_REQUIRES_REVIEW");
            await outboundRestrictions.EnsureBusinessCustomerOutboundAllowedAsync(embedded.Id, "daily_limit_acceptance", ct);
            await complianceGate.EnsureBusinessCanInitiateMoneyMovementAsync(embedded.BusinessProfileId, ProviderCode.Blaaiz, ct);
            var mappings = await db.ProviderCustomers.AsNoTracking().Where(x => x.BusinessCustomerId == embedded.Id &&
                x.ProviderCode == ProviderCode.Blaaiz && !x.IsDeleted).ToListAsync(ct);
            if (mappings.Count != 1 || string.IsNullOrWhiteSpace(mappings[0].ProviderCustomerId) ||
                mappings[0].CustomerProfileId.HasValue || mappings[0].BusinessProfileId.HasValue &&
                    mappings[0].BusinessProfileId != embedded.BusinessProfileId ||
                !string.Equals(mappings[0].ProviderStatus, "VERIFIED", StringComparison.OrdinalIgnoreCase))
                throw Invalid("DAILY_LIMIT_EMBEDDED_VERIFICATION_REQUIRED");
        }
    }

    private async Task NoReviewAsync(ComplianceDailyLimitSubjectKey subject, CancellationToken ct)
    {
        if (await db.ComplianceDailyLimitReservations.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.RequiresOperationalReview)
            .Join(db.ComplianceDailyLimitUsages.IgnoreQueryFilters().AsNoTracking(), r => r.UsageId, u => u.Id, (r, u) => u)
            .AnyAsync(u => u.SubjectType == subject.SubjectType && u.SubjectId == subject.SubjectId, ct))
            throw Invalid("DAILY_LIMIT_SUBJECT_REQUIRES_OPERATIONAL_REVIEW");
    }

    private async Task AssignedUsageAsync(ComplianceDailyLimitUsage usage, ComplianceDailyLimitSubjectKey subject,
        ComplianceDailyLimitSubjectAssignment assignment, bool locked, CancellationToken ct)
    {
        if (usage.IsDeleted || !SameSubject(usage, subject) || usage.CustomerType != assignment.CustomerType ||
            usage.JurisdictionId != assignment.JurisdictionId)
            throw Invalid("DAILY_LIMIT_FROZEN_SUBJECT_REQUIRES_REVIEW");
        var query = locked ? db.ComplianceJurisdictions.FromSqlInterpolated(
            $"SELECT * FROM \"ComplianceJurisdictions\" WHERE \"Id\"={usage.JurisdictionId} FOR SHARE") : db.ComplianceJurisdictions;
        // A later day's timezone policy cannot move an already accepted hold
        // into a new bucket. During its original day, configuration must match.
        var originalDayStillOpen = Now() < usage.WindowEndUtc;
        if (!await query.IgnoreQueryFilters().AsNoTracking().AnyAsync(x => x.Id == usage.JurisdictionId &&
                x.IsActive && !x.IsDeleted && (!originalDayStillOpen || x.TimeZoneId == usage.TimeZoneId), ct))
            throw Invalid("DAILY_LIMIT_JURISDICTION_REQUIRES_REVIEW");
    }

    private async Task<BudgetContext> ContextAsync(ComplianceDailyLimitSubjectKey subject,
        ComplianceDailyLimitSubjectAssignment assignment, DateTime now, bool locked, CancellationToken ct)
    {
        var jurisdictions = locked ? db.ComplianceJurisdictions.FromSqlInterpolated(
            $"SELECT * FROM \"ComplianceJurisdictions\" WHERE \"Id\"={assignment.JurisdictionId} FOR SHARE") : db.ComplianceJurisdictions;
        var jurisdiction = await jurisdictions.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x => x.Id == assignment.JurisdictionId, ct);
        if (jurisdiction is null || jurisdiction.IsDeleted || !jurisdiction.IsActive) throw Invalid("DAILY_LIMIT_JURISDICTION_REQUIRED");
        var open = await db.ComplianceDailyLimitUsages.IgnoreQueryFilters().AsNoTracking().Where(x =>
            x.SubjectType == subject.SubjectType && x.SubjectId == subject.SubjectId &&
            x.WindowStartUtc <= now && x.WindowEndUtc > now).ToListAsync(ct);
        if (open.Count > 1) throw Invalid("DAILY_LIMIT_OVERLAPPING_DAY_REQUIRES_REVIEW");
        ComplianceDailyLimitPolicyVersion policy;
        ComplianceDailyLimitWindow window;
        if (open.Count == 1)
        {
            policy = await PolicyAsync(open[0].OpeningPolicyVersionId, locked, ct);
            window = Window(open[0]);
            ValidateUsage(open[0], subject, assignment, policy, window);
        }
        else
        {
            policy = await db.ComplianceDailyLimitPolicyVersions.IgnoreQueryFilters().AsNoTracking().Where(x =>
                x.JurisdictionId == assignment.JurisdictionId && x.CustomerType == assignment.CustomerType &&
                x.Status == ComplianceDailyLimitPolicyStatus.Published && x.EffectiveFromUtc <= now && !x.IsDeleted)
                .OrderByDescending(x => x.EffectiveFromUtc).FirstOrDefaultAsync(ct)
                ?? throw Invalid("DAILY_LIMIT_POLICY_REQUIRED");
            if (locked) policy = await PolicyAsync(policy.Id, true, ct);
            window = ComplianceDailyLimitCalendar.GetWindow(now, policy.TimeZoneId);
            if (policy.EffectiveFromUtc > window.WindowStartUtc) throw Invalid("DAILY_LIMIT_POLICY_MUST_BEGIN_AT_DAY_BOUNDARY");
            if (await db.ComplianceDailyLimitUsages.IgnoreQueryFilters().AsNoTracking().AnyAsync(x =>
                x.SubjectType == subject.SubjectType && x.SubjectId == subject.SubjectId &&
                (x.UsageDate == window.UsageDate || x.WindowStartUtc < window.WindowEndUtc && x.WindowEndUtc > window.WindowStartUtc), ct))
                throw Invalid("DAILY_LIMIT_DAY_CONFIGURATION_REQUIRES_REVIEW");
        }
        if (policy.JurisdictionId != assignment.JurisdictionId || policy.CustomerType != assignment.CustomerType ||
            policy.IsDeleted || !policy.PublishedAtUtc.HasValue || !policy.PublishedByUserId.HasValue ||
            policy.Status is not (ComplianceDailyLimitPolicyStatus.Published or ComplianceDailyLimitPolicyStatus.Retired) ||
            policy.TimeZoneId != jurisdiction.TimeZoneId)
            throw Invalid("DAILY_LIMIT_POLICY_REQUIRES_REVIEW");
        _ = ComplianceDailyLimitMath.Remaining(policy.DailyLimit, 0, 0);
        await FiatAsync(policy.ReferenceCurrencyCode, ct);
        return new(policy, window);
    }

    private async Task<ComplianceDailyLimitPolicyVersion> PolicyAsync(Guid id, bool locked, CancellationToken ct)
    {
        var query = locked ? db.ComplianceDailyLimitPolicyVersions.FromSqlInterpolated(
            $"SELECT * FROM \"ComplianceDailyLimitPolicyVersions\" WHERE \"Id\"={id} FOR SHARE") : db.ComplianceDailyLimitPolicyVersions;
        return await query.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Invalid("DAILY_LIMIT_POLICY_REQUIRED");
    }

    private async Task ValidateOperationHistoryAsync(List<ComplianceDailyLimitReservation> history,
        ComplianceDailyLimitSubjectKey subject, string currency, decimal principal, Guid? expectedReleasedId, CancellationToken ct)
    {
        if (history.Any(x => x.IsDeleted || x.RequiresOperationalReview || x.LateConsumedAtUtc.HasValue) ||
            history.Count(x => x.Status != ComplianceDailyLimitReservationStatus.Released) > 1)
            throw Invalid("DAILY_LIMIT_OPERATION_HISTORY_REQUIRES_REVIEW");
        foreach (var r in history)
        {
            var u = await UsageAsync(r.UsageId, ct);
            if (u.IsDeleted || !SameSubject(u, subject) || r.SourceCurrencyCode != currency || r.SourcePrincipal != principal)
                throw Invalid("DAILY_LIMIT_OPERATION_FACTS_CHANGED");
        }
        if (history.All(x => x.Status == ComplianceDailyLimitReservationStatus.Released) &&
            (!expectedReleasedId.HasValue || history[0].Id != expectedReleasedId || history[0].ReleasedAtUtc is null))
            throw Invalid("DAILY_LIMIT_RELEASED_OPERATION_REQUIRES_EXPLICIT_RETRY");
        if (expectedReleasedId.HasValue && (history[0].Id != expectedReleasedId || history[0].Status != ComplianceDailyLimitReservationStatus.Released))
            throw Invalid("DAILY_LIMIT_RETRY_BINDING_CHANGED");
    }

    private Task<List<ComplianceDailyLimitReservation>> OperationHistoryAsync(ComplianceDailyLimitOperationType type,
        Guid id, CancellationToken ct) => db.ComplianceDailyLimitReservations.IgnoreQueryFilters().AsNoTracking()
        .Where(x => x.OperationType == type && x.OperationId == id).OrderByDescending(x => x.AttemptNumber).ToListAsync(ct);

    private async Task<(ComplianceDailyLimitReservation Reservation, ComplianceDailyLimitUsage Usage)> LockedReceiptAsync(Guid id, CancellationToken ct)
    {
        if (id == Guid.Empty) throw Invalid("DAILY_LIMIT_RECEIPT_REQUIRED");
        var initial = await ReservationAsync(id, ct);
        var usage = await UsageAsync(initial.UsageId, ct);
        await SubjectLockAsync(new(usage.SubjectType, usage.SubjectId, usage.TenantBusinessProfileId), ct);
        await OperationLockAsync(initial.OperationType, initial.OperationId, ct);
        var reservation = await ReservationAsync(id, ct);
        if (reservation.UsageId != initial.UsageId || reservation.OperationType != initial.OperationType ||
            reservation.OperationId != initial.OperationId)
            throw Invalid("DAILY_LIMIT_RECEIPT_CHANGED");
        // Settlement accounts for real spend even if a record was soft-deleted.
        var currentUsage = await UsageAsync(initial.UsageId, ct);
        if (!SameSubject(currentUsage, new(usage.SubjectType, usage.SubjectId, usage.TenantBusinessProfileId)))
            throw Invalid("DAILY_LIMIT_RECEIPT_SUBJECT_CHANGED");
        return (reservation, currentUsage);
    }

    private Task<ComplianceDailyLimitReservation> ReservationAsync(Guid id, CancellationToken ct) =>
        db.ComplianceDailyLimitReservations.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == id, ct);
    private Task<ComplianceDailyLimitUsage> UsageAsync(Guid id, CancellationToken ct) =>
        db.ComplianceDailyLimitUsages.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == id, ct);
    private Task OperationLockAsync(ComplianceDailyLimitOperationType type, Guid id, CancellationToken ct) =>
        LockAsync($"ComplianceDailyLimit:Operation:{(int)type}:{id:N}", ct);
    private Task SubjectLockAsync(ComplianceDailyLimitSubjectKey subject, CancellationToken ct) =>
        LockAsync($"ComplianceDailyLimit:Subject:{(int)subject.SubjectType}:{subject.SubjectId:N}", ct);
    private async Task LockAsync(string key, CancellationToken ct) =>
        _ = await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
    private async Task FiatAsync(string currency, CancellationToken ct)
    {
        if (!await db.Assets.AsNoTracking().AnyAsync(x => x.Code == currency && x.Type == AssetType.Fiat && x.IsSupported, ct))
            throw Invalid("DAILY_LIMIT_FIAT_CURRENCY_REQUIRED");
    }
    private void RequireTransaction()
    {
        if (db.Database.CurrentTransaction is null || db.Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL")
            throw Invalid("DAILY_LIMIT_CALLER_POSTGRES_TRANSACTION_REQUIRED");
    }
    private DateTime Now() => clock.GetUtcNow().UtcDateTime;
    private static void ValidateInput(ComplianceDailyLimitSubjectKey subject, ComplianceDailyLimitOperationType type,
        Guid operationId, string currency, decimal principal)
    {
        ArgumentNullException.ThrowIfNull(subject);
        if (subject.SubjectId == Guid.Empty || operationId == Guid.Empty || !Enum.IsDefined(type) ||
            !Enum.IsDefined(subject.SubjectType) || string.IsNullOrWhiteSpace(currency) || currency != currency.Trim().ToUpperInvariant() ||
            subject.SubjectType == ComplianceDailyLimitSubjectType.CustomerProfile && subject.TenantBusinessProfileId.HasValue ||
            subject.SubjectType == ComplianceDailyLimitSubjectType.BusinessProfile && subject.TenantBusinessProfileId != subject.SubjectId ||
            subject.SubjectType == ComplianceDailyLimitSubjectType.BusinessCustomer && (!subject.TenantBusinessProfileId.HasValue || subject.TenantBusinessProfileId == Guid.Empty))
            throw Invalid("DAILY_LIMIT_SUBJECT_OR_OPERATION_INVALID");
        _ = ComplianceDailyLimitMath.ToReferenceAmount(principal, 1);
    }
    private static decimal ValidateValuation(ComplianceDailyLimitValuation valuation, string source,
        string reference, decimal principal, DateTime now)
    {
        if (valuation.SourceCurrencyCode != source || valuation.ReferenceCurrencyCode != reference ||
            string.IsNullOrWhiteSpace(valuation.RateSource) || valuation.RateSource.Length > 100 ||
            (source == reference ? valuation.Rate != 1 || valuation.ObservationId.HasValue || valuation.ObservedAtUtc.HasValue :
                !valuation.ObservationId.HasValue || valuation.ObservationId == Guid.Empty || !valuation.ObservedAtUtc.HasValue ||
                valuation.ObservedAtUtc.Value.Kind != DateTimeKind.Utc || valuation.ObservedAtUtc > now))
            throw Invalid("DAILY_LIMIT_VALUATION_INVALID");
        return ComplianceDailyLimitMath.ToReferenceAmount(principal, valuation.Rate);
    }
    private static bool SameSubject(ComplianceDailyLimitUsage usage, ComplianceDailyLimitSubjectKey subject) =>
        usage.SubjectType == subject.SubjectType && usage.SubjectId == subject.SubjectId && usage.TenantBusinessProfileId == subject.TenantBusinessProfileId;
    private static void ValidateUsage(ComplianceDailyLimitUsage usage, ComplianceDailyLimitSubjectKey subject,
        ComplianceDailyLimitSubjectAssignment assignment, ComplianceDailyLimitPolicyVersion policy, ComplianceDailyLimitWindow window)
    {
        if (usage.IsDeleted || !SameSubject(usage, subject) || usage.CustomerType != assignment.CustomerType ||
            usage.JurisdictionId != assignment.JurisdictionId || usage.ReferenceCurrencyCode != policy.ReferenceCurrencyCode ||
            usage.OpeningPolicyVersionId != policy.Id || Window(usage) != window || usage.TimeZoneId != policy.TimeZoneId)
            throw Invalid("DAILY_LIMIT_FROZEN_DAY_REQUIRES_REVIEW");
    }
    private static ComplianceDailyLimitWindow Window(ComplianceDailyLimitUsage u) =>
        new(u.UsageDate, u.TimeZoneId, u.WindowStartUtc, u.WindowEndUtc);
    private static ComplianceDailyLimitValuation Valuation(ComplianceDailyLimitReservation r) =>
        new(r.SourceCurrencyCode, r.ReferenceCurrencyCode, r.FxRate, r.FxRateObservationId, r.FxObservedAtUtc, r.FxRateSource);
    private static ComplianceDailyLimitReservationReceipt Receipt(ComplianceDailyLimitReservation r, ComplianceDailyLimitUsage u) =>
        new(r.Id, r.UsageId, r.OperationType, r.OperationId, r.AttemptNumber, r.Status, u.UsageDate, r.ReferenceAmount, r.ReferenceCurrencyCode);
    private static ComplianceLimitExceededException Invalid(string code) =>
        new(code, "The transaction cannot proceed under the daily sending policy. Refresh or contact support.");
    private sealed record BudgetContext(ComplianceDailyLimitPolicyVersion Policy, ComplianceDailyLimitWindow Window);
}
