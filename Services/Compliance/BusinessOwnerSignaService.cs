using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KorridorX.Configuration;
using KorridorX.Dtos.Compliance;
using KorridorX.Data;
using KorridorX.Exceptions;
using KorridorX.Models.Audit;
using KorridorX.Models.Compliance;
using KorridorX.Models.Customers;
using KorridorX.Models.Enums;
using KorridorX.Models.Providers;
using KorridorX.Providers.Remittance.Blaaiz;
using KorridorX.Providers.Remittance.Blaaiz.Models;
using KorridorX.Services.BusinessTransfers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace KorridorX.Services.Compliance;

// Blaaiz initiates these sessions after an operator coordinates the owner details.
// This service never creates a session or links an individual payment customer.
public sealed class BusinessOwnerSignaService : IBusinessOwnerSignaService
{
    private readonly AppDbContext _db;
    private readonly IBlaaizSignaClient _client;
    private readonly IBusinessAccessService _access;
    private readonly IComplianceCaseService _cases;
    private readonly BusinessOwnerSignaWorkflowPolicy _identity;
    private readonly SignaOptions _options;
    private readonly BusinessOwnerSignaOptions _ownerOptions;
    private const int LeaseSeconds = 180;

    public BusinessOwnerSignaService(AppDbContext db, IBlaaizSignaClient client,
        IBusinessAccessService access, IComplianceCaseService cases,
        BusinessOwnerSignaWorkflowPolicy identity, IOptions<SignaOptions> options,
        IOptions<BusinessOwnerSignaOptions> ownerOptions)
    {
        _db = db; _client = client; _access = access; _cases = cases;
        _identity = identity; _options = options.Value; _ownerOptions = ownerOptions.Value;
    }

    public async Task<BusinessOwnerSignaStatusDto> RequestAsync(Guid userId, Guid applicationId, Guid ownerId, CancellationToken ct = default)
    {
        EnsureEnabled();
        await using var lease = await AcquireAsync(userId, applicationId, ownerId, true, false, ct);
        var subject = await SubjectAsync(applicationId, ownerId, ct);
        var history = await _db.BusinessOwnerSignaAttempts.AsNoTracking()
            .Where(x => x.BusinessBeneficialOwnerId == ownerId).ToListAsync(ct);
        BusinessOwnerSignaCoordinationPolicy.ValidateHistory(history);
        var current = history.SingleOrDefault(x => x.IsCurrent);
        if (current is not null)
        {
            ValidateBinding(current, subject);
            return Status(subject, current);
        }
        var connection = _client.CaptureConnection();
        var id = Guid.NewGuid();
        var identity = _identity.Capture(subject.Owner, id);
        var attempt = new BusinessOwnerSignaAttempt
        {
            Id = id, BusinessKybApplicationId = applicationId, BusinessProfileId = subject.Application.BusinessProfileId,
            BusinessBeneficialOwnerId = ownerId, ProviderCustomerMappingId = subject.Mapping.Id,
            ProviderCustomerId = subject.Mapping.ProviderCustomerId, ProviderOwnerId = subject.Owner.ProviderOwnerId!,
            OriginalOwnerProviderStatus = subject.Owner.ProviderStatus,
            ConnectionFingerprint = connection.Fingerprint, ProviderBusinessId = connection.ProviderBusinessId,
            CustomerReference = "kx-owner-" + ownerId.ToString("N") + "-" + id.ToString("N"),
            RequirementsJson = JsonSerializer.Serialize(SignaKycWorkflowPolicy.Requirements(_options.RequireProofOfAddress)),
            OwnerSnapshotFingerprint = identity.Fingerprint, FullDocumentHash = identity.FullDocumentHash,
            ProtectedDocumentHashKey = identity.ProtectedDocumentHashKey,
            BusinessSnapshotFingerprint = BusinessOwnerSignaCoordinationPolicy.BusinessFingerprint(subject.Application.BusinessProfile),
            AttemptNumber = checked((history.Select(x => (int?)x.AttemptNumber).Max() ?? 0) + 1),
            CoordinationStatus = BusinessOwnerSignaCoordinationStatus.AwaitingProviderSession,
            CreatedByUserId = userId
        };
        _db.BusinessOwnerSignaAttempts.Add(attempt);
        Audit(attempt, userId, "OwnerSignaRequested");
        await _db.SaveChangesAsync(ct);
        return Status(subject, attempt);
    }

    public async Task<BusinessOwnerSignaStatusDto> GetStatusAsync(Guid userId, Guid applicationId, Guid ownerId, CancellationToken ct = default)
    {
        await EnsureBusinessAccessAsync(userId, applicationId, false, ct);
        var subject = await SubjectAsync(applicationId, ownerId, ct);
        var current = await CurrentAsync(ownerId, ct);
        var history = await _db.BusinessOwnerSignaAttempts.AsNoTracking().Where(x => x.BusinessBeneficialOwnerId == ownerId).ToListAsync(ct);
        return Status(subject, current) with { CanRequest = _options.IsEnabled && _ownerOptions.IsEnabled && BusinessOwnerSignaCoordinationPolicy.CanRequest(history) };
    }

    public async Task<BusinessOwnerSignaStatusDto> RefreshAsync(Guid userId, Guid applicationId, Guid ownerId, CancellationToken ct = default)
    {
        EnsureEnabled();
        await using var lease = await AcquireAsync(userId, applicationId, ownerId, true, false, ct);
        var subject = await SubjectAsync(applicationId, ownerId, ct);
        var attempt = await CurrentAsync(ownerId, ct) ?? throw MissingAttempt();
        ValidateBinding(attempt, subject);
        await ReconcileLockedAsync(attempt.Id, ct);
        await EnsureBusinessAccessAsync(userId, applicationId, true, ct);
        return Status(await SubjectAsync(applicationId, ownerId, ct), await AttemptAsync(attempt.Id, ct));
    }

    public async Task<BusinessOwnerSignaLaunchDto> LaunchAsync(Guid userId, Guid applicationId, Guid ownerId, CancellationToken ct = default)
    {
        EnsureEnabled();
        await using var lease = await AcquireAsync(userId, applicationId, ownerId, true, false, ct);
        var subject = await SubjectAsync(applicationId, ownerId, ct);
        var attempt = await CurrentAsync(ownerId, ct) ?? throw MissingAttempt();
        ValidateBinding(attempt, subject);
        if (attempt.CoordinationStatus != BusinessOwnerSignaCoordinationStatus.SessionBound ||
            attempt.SessionStatus != SignaVerificationSessionStatus.AwaitingInput || string.IsNullOrWhiteSpace(attempt.ProviderSessionId))
            throw new InvalidOperationException("Owner verification is not waiting for capture. Refresh its status.");
        var operation = await ClaimAsync(attempt.Id, "launch", ct);
        try
        {
            var link = await _client.IssueVerificationLinkAsync(attempt.ProviderSessionId, ct);
            subject = await SubjectAsync(applicationId, ownerId, ct);
            attempt = await LeasedAsync(attempt.Id, operation, ct);
            ValidateBinding(attempt, subject);
            await EnsureBusinessAccessAsync(userId, applicationId, true, ct);
            if (!Uri.TryCreate(link.VerificationLink, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                !string.IsNullOrEmpty(uri.UserInfo) || link.LinkExpiresAt is null || link.LinkExpiresAt <= DateTime.UtcNow)
                throw new SignaWorkflowException("OWNER_INVALID_LAUNCH_RESPONSE");
            attempt.VerificationLinkExpiresAtUtc = link.LinkExpiresAt;
            Touch(attempt);
            await _db.SaveChangesAsync(ct);
            return new(applicationId, ownerId, attempt.Id, link.VerificationLink, link.LinkExpiresAt);
        }
        finally { await ReleaseAsync(attempt.Id, operation, CancellationToken.None); }
    }

    public async Task<BusinessOwnerSignaStatusDto> GetAdminStatusAsync(Guid actorId, Guid applicationId, Guid ownerId, Guid attemptId, CancellationToken ct = default)
    {
        await EnsureAdminAsync(actorId, ct);
        var attempt = await TargetAsync(applicationId, ownerId, attemptId, false, ct);
        await EnsureStoredRelationshipAsync(attempt, ct);
        var subject = await TryCurrentSubjectAsync(attempt, ct);
        return subject is null ? Status(applicationId, ownerId, attempt, false) : Status(subject, attempt);
    }

    public async Task<BusinessOwnerSignaHandoffDto> PrepareHandoffAsync(Guid actorId, Guid applicationId, Guid ownerId, Guid attemptId, string reason, CancellationToken ct = default)
    {
        EnsureEnabled();
        reason = Reason(reason);
        await using var lease = await AcquireAsync(actorId, applicationId, ownerId, true, true, ct);
        var subject = await SubjectAsync(applicationId, ownerId, ct);
        var attempt = await TargetAsync(applicationId, ownerId, attemptId, true, ct, true);
        ValidateBinding(attempt, subject);
        EnsureAwaitingHandoff(attempt);
        attempt.HandoffPreparedAtUtc = DateTime.UtcNow;
        attempt.HandoffPreparedByUserId = actorId;
        attempt.HandoffPreparationReason = reason;
        Touch(attempt, actorId);
        Audit(attempt, actorId, "OwnerSignaHandoffPrepared", reason);
        await _db.SaveChangesAsync(ct);
        return new(applicationId, ownerId, attemptId, attempt.Revision, attempt.ProviderBusinessId,
            attempt.ProviderCustomerId, attempt.ProviderOwnerId, attempt.CustomerReference,
            JsonSerializer.Deserialize<string[]>(attempt.RequirementsJson) ?? [], "HOSTED",
            subject.Owner.FirstName, subject.Owner.LastName, subject.Owner.DateOfBirth,
            subject.Owner.Email, subject.Owner.CountryCode);
    }

    public async Task<BusinessOwnerSignaStatusDto> RecordHandoffAsync(Guid actorId, Guid applicationId, Guid ownerId, Guid attemptId, string reason, string externalReference, long expectedRevision, CancellationToken ct = default)
    {
        EnsureEnabled();
        reason = Reason(reason);
        externalReference = BusinessOwnerSignaCoordinationPolicy.ExternalReference(externalReference);
        await using var lease = await AcquireAsync(actorId, applicationId, ownerId, true, true, ct);
        var subject = await SubjectAsync(applicationId, ownerId, ct);
        var attempt = await TargetAsync(applicationId, ownerId, attemptId, true, ct, true);
        ValidateBinding(attempt, subject);
        Revision(attempt, expectedRevision);
        EnsureAwaitingHandoff(attempt);
        if (attempt.HandoffRecordedAtUtc.HasValue)
        {
            if (attempt.HandoffReference != externalReference)
                throw new InvalidOperationException("A different provider handoff is already recorded. Contact operations.");
            return Status(subject, attempt);
        }
        attempt.HandoffRecordedAtUtc = DateTime.UtcNow;
        attempt.HandoffRecordedByUserId = actorId;
        attempt.HandoffReference = externalReference;
        attempt.HandoffReason = reason;
        attempt.CoordinationStatus = BusinessOwnerSignaCoordinationStatus.HandoffRecorded;
        Touch(attempt, actorId);
        Audit(attempt, actorId, "OwnerSignaHandoffRecorded", reason);
        await _db.SaveChangesAsync(ct);
        return Status(subject, attempt);
    }

    public async Task<BusinessOwnerSignaStatusDto> BindSessionAsync(Guid actorId, Guid applicationId, Guid ownerId, Guid attemptId, string providerSessionId, string reason, long expectedRevision, CancellationToken ct = default)
    {
        EnsureEnabled();
        reason = Reason(reason);
        if (!Guid.TryParse(providerSessionId, out var sessionId) || sessionId == Guid.Empty)
            throw new InvalidOperationException("A provider session UUID is required.");
        var canonicalId = sessionId.ToString("D");
        await using var lease = await AcquireAsync(actorId, applicationId, ownerId, true, true, ct);
        var subject = await SubjectAsync(applicationId, ownerId, ct);
        var attempt = await TargetAsync(applicationId, ownerId, attemptId, true, ct);
        ValidateBinding(attempt, subject);
        Revision(attempt, expectedRevision);
        if (!attempt.HandoffRecordedAtUtc.HasValue)
            throw new InvalidOperationException("Record the provider handoff before binding its session.");
        if (attempt.ProviderSessionId is not null)
        {
            if (!SignaKycWorkflowPolicy.SameProviderId(attempt.ProviderSessionId, canonicalId))
                throw new SignaWorkflowException("OWNER_SESSION_ALREADY_BOUND");
            return Status(subject, attempt);
        }
        EnsureAwaitingHandoff(attempt);
        await using var bindingLease = await SignaSessionBindingLease.AcquireAsync(_db, attempt.ConnectionFingerprint, canonicalId, ct);
        await EnsureSessionAvailableAsync(attempt.Id, attempt.ConnectionFingerprint, canonicalId, ct);
        var operation = await ClaimAsync(attempt.Id, "bind", ct);
        try
        {
            var session = await _client.GetSessionAsync(canonicalId, ct);
            subject = await SubjectAsync(applicationId, ownerId, ct);
            attempt = await LeasedAsync(attempt.Id, operation, ct);
            ValidateBinding(attempt, subject);
            await EnsureAdminAsync(actorId, ct);
            if (!SignaKycWorkflowPolicy.SameProviderId(session.Id, canonicalId))
                throw new SignaWorkflowException("OWNER_SESSION_RESPONSE_MISMATCH");
            BusinessOwnerSignaWorkflowPolicy.ValidateSession(attempt, session, _client.GetConnectionFingerprint());
            await EnsureSessionAvailableAsync(attempt.Id, attempt.ConnectionFingerprint, canonicalId, ct);
            // Only authoritative GET validation can turn the candidate ID into a durable binding.
            attempt.ProviderSessionId = canonicalId;
            attempt.SessionStatus = SignaKycWorkflowPolicy.ParseStatus(session.Status);
            attempt.CoordinationStatus = BusinessOwnerSignaCoordinationStatus.SessionBound;
            attempt.BoundAtUtc = DateTime.UtcNow;
            attempt.BoundByUserId = actorId;
            attempt.BindReason = reason;
            attempt.NextReconcileAtUtc = DateTime.UtcNow;
            Touch(attempt, actorId);
            Audit(attempt, actorId, "OwnerSignaSessionBound", reason);
            await _db.SaveChangesAsync(ct);
            await ApplySessionAsync(attempt.Id, operation, session, ct);
        }
        finally { await ReleaseAsync(attempt.Id, operation, CancellationToken.None); }
        return Status(await SubjectAsync(applicationId, ownerId, ct), await AttemptAsync(attempt.Id, ct));
    }

    public async Task<BusinessOwnerSignaStatusDto> RefreshAdminAsync(Guid actorId, Guid applicationId, Guid ownerId, Guid attemptId, CancellationToken ct = default)
    {
        EnsureEnabled();
        await using var lease = await AcquireStoredAsync(actorId, applicationId, ownerId, attemptId, ct);
        var attempt = await TargetAsync(applicationId, ownerId, attemptId, true, ct);
        Audit(attempt, actorId, "OwnerSignaAdminRefreshRequested");
        await _db.SaveChangesAsync(ct);
        await ReconcileLockedAsync(attempt.Id, ct, true);
        await EnsureAdminAsync(actorId, ct);
        attempt = await AttemptAsync(attempt.Id, ct);
        var subject = await TryCurrentSubjectAsync(attempt, ct);
        return subject is null ? Status(applicationId, ownerId, attempt, false) : Status(subject, attempt);
    }

    public async Task<BusinessOwnerSignaStatusDto> SupersedeAsync(Guid actorId, Guid applicationId, Guid ownerId, Guid attemptId, string reason, long expectedRevision, CancellationToken ct = default)
    {
        reason = Reason(reason);
        await EnsureAdminAsync(actorId, ct);
        var snapshot = await TargetAsync(applicationId, ownerId, attemptId, true, ct);
        await using var lease = await BusinessKybStartLease.AcquireAsync(_db, actorId, ct);
        await lease.LockBusinessAsync(snapshot.BusinessProfileId, ct);
        _db.ChangeTracker.Clear();
        await EnsureAdminAsync(actorId, ct);
        var attempt = await TargetAsync(applicationId, ownerId, attemptId, true, ct, true);
        await EnsureStoredRelationshipAsync(attempt, ct);
        Revision(attempt, expectedRevision);
        if (attempt.OperationLeaseUntilUtc > DateTime.UtcNow) throw Busy();
        if (attempt.ProviderSessionId is not null && !BusinessOwnerSignaCoordinationPolicy.IsWebhookSettled(attempt))
            throw new InvalidOperationException("Wait for a confirmed terminal provider outcome before superseding a bound owner verification.");
        // Local invalidation does not cancel a provider session or erase an AML/final-rejection history.
        attempt.IsCurrent = false;
        attempt.CoordinationStatus = BusinessOwnerSignaCoordinationStatus.Superseded;
        attempt.SupersededAtUtc = DateTime.UtcNow;
        attempt.SupersededByUserId = actorId;
        attempt.SupersedeReason = reason;
        attempt.NextReconcileAtUtc = null;
        Touch(attempt, actorId);
        Audit(attempt, actorId, "OwnerSignaSuperseded", reason);
        await _db.SaveChangesAsync(ct);
        return Status(applicationId, ownerId, attempt, false);
    }

    public async Task ReconcileAttemptAsync(Guid attemptId, CancellationToken ct = default)
    {
        if (!_options.IsEnabled || !_ownerOptions.IsEnabled) return;
        var attempt = await _db.BusinessOwnerSignaAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == attemptId, ct);
        if (attempt is null || !attempt.IsCurrent || attempt.IsDeleted || attempt.ProviderSessionId is null) return;
        await using var lease = await BusinessKybStartLease.AcquireAsync(_db, Guid.Empty, ct);
        await lease.LockBusinessAsync(attempt.BusinessProfileId, ct);
        await ReconcileLockedAsync(attemptId, ct);
    }

    private async Task ReconcileLockedAsync(Guid attemptId, CancellationToken ct, bool auditedAdminRetry = false)
    {
        var attempt = await AttemptAsync(attemptId, ct);
        if (!attempt.IsCurrent || attempt.IsDeleted || attempt.ProviderSessionId is null) return;
        if (BusinessOwnerSignaCoordinationPolicy.RequiresManualReview(attempt) && !auditedAdminRetry) return;
        var operation = await ClaimAsync(attemptId, "reconcile", ct);
        try
        {
            EnsureConnection(attempt);
            var session = await _client.GetSessionAsync(attempt.ProviderSessionId, ct);
            await ApplySessionAsync(attemptId, operation, session, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (SignaWorkflowException ex) { await SaveFailureAsync(attemptId, operation, ex.Code, true, ct); }
        catch (BlaaizSignaException) { await SaveFailureAsync(attemptId, operation, "OWNER_PROVIDER_RECONCILIATION_PENDING", false, ct); }
        finally { await ReleaseAsync(attemptId, operation, CancellationToken.None); }
    }

    private async Task ApplySessionAsync(Guid id, Guid operation, BlaaizSignaSession session, CancellationToken ct)
    {
        var attempt = await LeasedAsync(id, operation, ct);
        BusinessOwnerSignaWorkflowPolicy.ValidateSession(attempt, session, _client.GetConnectionFingerprint());
        var subject = await TryCurrentSubjectAsync(attempt, ct);
        var status = SignaKycWorkflowPolicy.ParseStatus(session.Status);
        attempt.SessionStatus = status;
        attempt.SessionCreatedAtUtc = session.CreatedAt;
        attempt.SessionExpiresAtUtc = session.ExpiresAt;
        attempt.CompletedAtUtc = session.CompletedAt;
        attempt.AmlStatus = session.AmlScreening?.Status;
        attempt.AmlMatchTypesJson = JsonSerializer.Serialize(session.AmlScreening?.MatchTypes ?? []);
        attempt.RejectionType = session.Rejection?.Type;
        attempt.SafeRejectionReason = attempt.AmlStatus == "MATCH" ? "This verification could not be completed."
            : SignaKycWorkflowPolicy.UserReason(session.Rejection?.Reason);
        attempt.LastReconciledAtUtc = DateTime.UtcNow;
        attempt.CoordinationStatus = status == SignaVerificationSessionStatus.Approved
            ? BusinessOwnerSignaCoordinationStatus.ReviewRequired
            : SignaKycWorkflowPolicy.IsTerminal(status) ? BusinessOwnerSignaCoordinationStatus.Failed : BusinessOwnerSignaCoordinationStatus.SessionBound;
        attempt.LastErrorCode = null;
        attempt.SafeLastError = null;
        attempt.RetryCount = 0;
        attempt.NextReconcileAtUtc = BusinessOwnerSignaCoordinationPolicy.RequiresReconciliation(status) ? NextReconcile() : null;
        if (subject is null)
        {
            // Keep observing the original session until its terminal result, including a late AML match.
            // A changed local owner/company may never inherit identity approval from that session.
            attempt.CoordinationStatus = BusinessOwnerSignaCoordinationStatus.ReviewRequired;
            attempt.LastErrorCode = "OWNER_BINDING_CHANGED";
            attempt.SafeLastError = "The original owner verification requires restricted review.";
            if (SignaKycWorkflowPolicy.IsTerminal(status)) attempt.NextReconcileAtUtc = null;
        }
        Touch(attempt);
        if (attempt.AmlStatus == "MATCH") await EnsureAmlCaseAsync(attempt, subject, ct);
        await _db.SaveChangesAsync(ct);
        if (subject is null || status != SignaVerificationSessionStatus.Approved) return;
        try { BusinessOwnerSignaWorkflowPolicy.ValidateApprovedSession(attempt, session, _client.GetConnectionFingerprint()); }
        catch (SignaWorkflowException)
        {
            await SaveFailureAsync(id, operation, "OWNER_APPROVAL_REQUIRES_REVIEW", true, ct);
            return;
        }

        // The durable approved verdict remains scheduled until identity is matched or explicitly held for review.
        await RenewAsync(attempt.Id, operation, ct);
        var applicant = await _client.GetApplicantDataAsync(attempt.ProviderSessionId!, ct);
        subject = await SubjectAsync(attempt.BusinessKybApplicationId, attempt.BusinessBeneficialOwnerId, ct);
        attempt = await LeasedAsync(id, operation, ct);
        ValidateBinding(attempt, subject);
        var country = await _db.Countries.AsNoTracking().SingleOrDefaultAsync(x => x.Code == subject.Owner.IdDocumentCountry, ct);
        try
        {
            _identity.ValidateApplicant(attempt, subject.Owner, applicant, country?.Iso3Code ?? "", DateTime.UtcNow);
        }
        catch (SignaWorkflowException)
        {
            await SaveFailureAsync(id, operation, "OWNER_IDENTITY_REQUIRES_REVIEW", true, ct);
            return;
        }
        attempt.CoordinationStatus = BusinessOwnerSignaCoordinationStatus.Verified;
        attempt.VerifiedAtUtc = DateTime.UtcNow;
        attempt.NextReconcileAtUtc = null;
        attempt.LastErrorCode = null;
        attempt.SafeLastError = null;
        Touch(attempt);
        await _db.SaveChangesAsync(ct);
        // Signa identity evidence never changes company KYB, owner ProviderStatus or upload readiness.
    }

    private async Task EnsureAmlCaseAsync(BusinessOwnerSignaAttempt attempt, Subject? subject, CancellationToken ct)
    {
        if (attempt.ComplianceCaseId.HasValue) return;
        var reference = attempt.Id.ToString("N");
        var screening = await _db.ScreeningRecords.SingleOrDefaultAsync(x => x.ProviderCode == "BlaaizSignaOwner" && x.ProviderReference == reference, ct);
        if (screening is null)
        {
            var subjectName = subject is not null ? subject.Owner.FirstName + " " + subject.Owner.LastName
                : "Original beneficial-owner verification";
            screening = new ScreeningRecord
            {
                ProviderCode = "BlaaizSignaOwner", ProviderReference = reference,
                BusinessProfileId = attempt.BusinessProfileId, BusinessBeneficialOwnerId = attempt.BusinessBeneficialOwnerId,
                SubjectType = ScreeningSubjectType.BusinessBeneficialOwner, Reason = ScreeningReason.Onboarding,
                Status = ScreeningStatus.PotentialMatch, IsBlocking = true,
                SubjectName = subjectName,
                ResultJson = JsonSerializer.Serialize(new { status = attempt.AmlStatus, match_types = sessionMatchTypes(attempt) })
            };
            _db.ScreeningRecords.Add(screening);
        }
        var complianceCase = await _cases.OpenScreeningCaseAsync(screening, null, ct);
        attempt.ComplianceCaseId = complianceCase.Id;
        static string[] sessionMatchTypes(BusinessOwnerSignaAttempt value) => JsonSerializer.Deserialize<string[]>(value.AmlMatchTypesJson) ?? [];
    }

    private async Task<BusinessKybStartLease> AcquireAsync(Guid actorId, Guid applicationId, Guid ownerId, bool manage, bool admin, CancellationToken ct)
    {
        if (admin) await EnsureAdminAsync(actorId, ct); else await EnsureBusinessAccessAsync(actorId, applicationId, manage, ct);
        var subject = await SubjectAsync(applicationId, ownerId, ct);
        var lease = await BusinessKybStartLease.AcquireAsync(_db, actorId, ct);
        try
        {
            await lease.LockBusinessAsync(subject.Application.BusinessProfileId, ct);
            _db.ChangeTracker.Clear();
            if (admin) await EnsureAdminAsync(actorId, ct); else await EnsureBusinessAccessAsync(actorId, applicationId, manage, ct);
            await SubjectAsync(applicationId, ownerId, ct);
            return lease;
        }
        catch { await lease.DisposeAsync(); throw; }
    }

    private async Task<BusinessKybStartLease> AcquireStoredAsync(Guid actorId, Guid applicationId, Guid ownerId, Guid attemptId, CancellationToken ct)
    {
        await EnsureAdminAsync(actorId, ct);
        var attempt = await TargetAsync(applicationId, ownerId, attemptId, true, ct);
        await EnsureStoredRelationshipAsync(attempt, ct);
        var lease = await BusinessKybStartLease.AcquireAsync(_db, actorId, ct);
        try
        {
            await lease.LockBusinessAsync(attempt.BusinessProfileId, ct);
            _db.ChangeTracker.Clear();
            await EnsureAdminAsync(actorId, ct);
            attempt = await TargetAsync(applicationId, ownerId, attemptId, true, ct);
            await EnsureStoredRelationshipAsync(attempt, ct);
            return lease;
        }
        catch { await lease.DisposeAsync(); throw; }
    }

    private async Task EnsureStoredRelationshipAsync(BusinessOwnerSignaAttempt attempt, CancellationToken ct)
    {
        if (!await _db.BusinessKybApplications.AsNoTracking().AnyAsync(x => x.Id == attempt.BusinessKybApplicationId &&
            x.BusinessProfileId == attempt.BusinessProfileId && x.Owners.Any(owner => owner.Id == attempt.BusinessBeneficialOwnerId), ct))
            throw new SignaWorkflowException("OWNER_BINDING_CHANGED");
    }

    private async Task<Subject?> TryCurrentSubjectAsync(BusinessOwnerSignaAttempt attempt, CancellationToken ct)
    {
        try
        {
            var subject = await SubjectAsync(attempt.BusinessKybApplicationId, attempt.BusinessBeneficialOwnerId, ct);
            ValidateBinding(attempt, subject);
            return subject;
        }
        catch (InvalidOperationException) { return null; }
    }

    private async Task<Subject> SubjectAsync(Guid applicationId, Guid ownerId, CancellationToken ct)
    {
        var application = await _db.BusinessKybApplications.AsNoTracking().Include(x => x.BusinessProfile).Include(x => x.Owners)
            .SingleOrDefaultAsync(x => x.Id == applicationId && !x.IsDeleted && !x.BusinessProfile.IsDeleted, ct)
            ?? throw new InvalidOperationException("Business KYB application not found.");
        var latest = await _db.BusinessKybApplications.AsNoTracking().Where(x => x.BusinessProfileId == application.BusinessProfileId && !x.IsDeleted)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Select(x => x.Id).FirstAsync(ct);
        if (latest != applicationId) throw new SignaWorkflowException("OWNER_APPLICATION_NOT_CURRENT");
        var owner = application.Owners.SingleOrDefault(x => x.Id == ownerId && !x.IsDeleted) ?? throw new InvalidOperationException("Business owner not found.");
        var mappings = await _db.ProviderCustomers.AsNoTracking().Where(x => x.ProviderCode == ProviderCode.Blaaiz &&
            x.BusinessProfileId == application.BusinessProfileId && x.BusinessCustomerId == null && x.CustomerProfileId == null && !x.IsDeleted).Take(2).ToListAsync(ct);
        if (mappings.Count != 1 || string.IsNullOrWhiteSpace(owner.ProviderOwnerId) || owner.ProviderOwnerId.Length > 150 ||
            string.IsNullOrWhiteSpace(owner.ProviderStatus) || owner.ProviderStatus.Length > 50 ||
            !SignaKycWorkflowPolicy.SameProviderId(mappings[0].ProviderCustomerId, application.ProviderApplicationId) ||
            !SignaKycWorkflowPolicy.SameProviderId(mappings[0].ProviderCustomerId, application.BusinessProfile.BlaaizBusinessCustomerId))
            throw new SignaWorkflowException("OWNER_PARENT_PROVIDER_BINDING_REQUIRES_REVIEW");
        return new(application, owner, mappings[0]);
    }

    private void ValidateBinding(BusinessOwnerSignaAttempt attempt, Subject subject)
    {
        var connection = _client.CaptureConnection();
        if (!attempt.IsCurrent || attempt.IsDeleted || attempt.BusinessKybApplicationId != subject.Application.Id ||
            attempt.BusinessProfileId != subject.Application.BusinessProfileId || attempt.BusinessBeneficialOwnerId != subject.Owner.Id ||
            attempt.ProviderCustomerMappingId != subject.Mapping.Id ||
            !SignaKycWorkflowPolicy.SameProviderId(attempt.ProviderCustomerId, subject.Mapping.ProviderCustomerId) ||
            !string.Equals(attempt.ProviderOwnerId, subject.Owner.ProviderOwnerId, StringComparison.Ordinal) ||
            attempt.ConnectionFingerprint != connection.Fingerprint || !SignaKycWorkflowPolicy.SameProviderId(attempt.ProviderBusinessId, connection.ProviderBusinessId) ||
            attempt.BusinessSnapshotFingerprint != BusinessOwnerSignaCoordinationPolicy.BusinessFingerprint(subject.Application.BusinessProfile))
            throw new SignaWorkflowException("OWNER_BINDING_CHANGED");
        _identity.ValidateOwnerSnapshot(attempt, subject.Owner);
    }

    private void EnsureConnection(BusinessOwnerSignaAttempt attempt)
    {
        var connection = _client.CaptureConnection();
        if (attempt.ConnectionFingerprint != connection.Fingerprint ||
            !SignaKycWorkflowPolicy.SameProviderId(attempt.ProviderBusinessId, connection.ProviderBusinessId))
            throw new SignaWorkflowException("OWNER_PROVIDER_CONNECTION_CHANGED");
    }

    private async Task EnsureBusinessAccessAsync(Guid actorId, Guid applicationId, bool manage, CancellationToken ct)
    {
        await EnsureActiveAsync(actorId, ct);
        var access = await _access.GetAccessAsync(actorId, ct);
        if (manage ? !BusinessKybAccessPolicy.CanManage(access) : !BusinessKybAccessPolicy.CanRead(access))
            throw new ForbiddenException("The authenticated user cannot access owner verification for this business.");
        if (!await _db.BusinessKybApplications.AsNoTracking().AnyAsync(x => x.Id == applicationId && x.BusinessProfileId == access.BusinessProfileId && !x.IsDeleted, ct))
            throw new ForbiddenException("The owner verification does not belong to the selected business.");
    }

    private async Task EnsureActiveAsync(Guid actorId, CancellationToken ct)
    {
        if (!await _db.Users.AsNoTracking().AnyAsync(x => x.Id == actorId && x.Status == UserStatus.Active, ct))
            throw new UnauthorizedAccessException("An active authenticated account is required.");
    }

    private async Task EnsureAdminAsync(Guid actorId, CancellationToken ct)
    {
        await EnsureActiveAsync(actorId, ct);
        var roles = new[] { "ADMIN", "SUPERADMIN", "COMPLIANCE" };
        if (!await _db.UserRoles.AsNoTracking().Where(x => x.UserId == actorId)
                .Join(_db.Roles.AsNoTracking(), membership => membership.RoleId, role => role.Id, (_, role) => role.NormalizedName)
                .AnyAsync(name => name != null && roles.Contains(name), ct))
            throw new ForbiddenException("This operation requires an authorised compliance administrator.");
    }

    private Task<BusinessOwnerSignaAttempt?> CurrentAsync(Guid ownerId, CancellationToken ct) =>
        _db.BusinessOwnerSignaAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.BusinessBeneficialOwnerId == ownerId && x.IsCurrent, ct);

    private Task<BusinessOwnerSignaAttempt> AttemptAsync(Guid id, CancellationToken ct) =>
        _db.BusinessOwnerSignaAttempts.AsNoTracking().SingleAsync(x => x.Id == id, ct);

    private async Task<BusinessOwnerSignaAttempt> TargetAsync(Guid applicationId, Guid ownerId, Guid attemptId, bool requireCurrent, CancellationToken ct, bool tracking = false)
    {
        var query = tracking ? _db.BusinessOwnerSignaAttempts.AsQueryable() : _db.BusinessOwnerSignaAttempts.AsNoTracking();
        var attempt = await query.SingleOrDefaultAsync(x => x.Id == attemptId && x.BusinessKybApplicationId == applicationId && x.BusinessBeneficialOwnerId == ownerId, ct)
            ?? throw MissingAttempt();
        if (attempt.IsDeleted || requireCurrent && !attempt.IsCurrent) throw new SignaWorkflowException("OWNER_ATTEMPT_NOT_CURRENT");
        return attempt;
    }

    private async Task<Guid> ClaimAsync(Guid id, string purpose, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var attempt = await _db.BusinessOwnerSignaAttempts.SingleAsync(x => x.Id == id && x.IsCurrent && !x.IsDeleted, ct);
        if (attempt.OperationLeaseUntilUtc > DateTime.UtcNow) throw Busy();
        var operation = Guid.NewGuid();
        attempt.OperationLeaseOwner = operation;
        attempt.OperationLeaseUntilUtc = DateTime.UtcNow.AddSeconds(LeaseSeconds);
        attempt.OperationLeasePurpose = purpose;
        Touch(attempt);
        await _db.SaveChangesAsync(ct);
        _db.ChangeTracker.Clear();
        return operation;
    }

    private async Task<BusinessOwnerSignaAttempt> LeasedAsync(Guid id, Guid operation, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        return await _db.BusinessOwnerSignaAttempts.SingleOrDefaultAsync(x => x.Id == id && x.IsCurrent && !x.IsDeleted &&
            x.OperationLeaseOwner == operation && x.OperationLeaseUntilUtc > DateTime.UtcNow, ct)
            ?? throw new SignaWorkflowException("OWNER_OPERATION_LEASE_CHANGED");
    }

    private async Task ReleaseAsync(Guid id, Guid operation, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        await _db.BusinessOwnerSignaAttempts.Where(x => x.Id == id && x.OperationLeaseOwner == operation)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.OperationLeaseOwner, (Guid?)null)
                .SetProperty(x => x.OperationLeaseUntilUtc, (DateTime?)null).SetProperty(x => x.OperationLeasePurpose, (string?)null), ct);
    }

    private async Task RenewAsync(Guid id, Guid operation, CancellationToken ct)
    {
        var attempt = await LeasedAsync(id, operation, ct);
        attempt.OperationLeaseUntilUtc = DateTime.UtcNow.AddSeconds(LeaseSeconds);
        Touch(attempt);
        await _db.SaveChangesAsync(ct);
        _db.ChangeTracker.Clear();
    }

    private async Task SaveFailureAsync(Guid id, Guid operation, string code, bool reviewRequired, CancellationToken ct)
    {
        var attempt = await LeasedAsync(id, operation, ct);
        attempt.LastErrorCode = code;
        attempt.SafeLastError = "Owner verification requires an update or restricted review.";
        attempt.RetryCount = checked(attempt.RetryCount + 1);
        attempt.CoordinationStatus = reviewRequired ? BusinessOwnerSignaCoordinationStatus.ReviewRequired : attempt.CoordinationStatus;
        attempt.NextReconcileAtUtc = reviewRequired ? null : NextReconcile();
        Touch(attempt);
        await _db.SaveChangesAsync(ct);
    }

    private async Task EnsureSessionAvailableAsync(Guid attemptId, string connection, string session, CancellationToken ct)
    {
        if (await _db.SignaVerificationAttempts.IgnoreQueryFilters().AsNoTracking().AnyAsync(x => x.ConnectionFingerprint == connection && x.ProviderSessionId == session, ct) ||
            await _db.BusinessOwnerSignaAttempts.IgnoreQueryFilters().AsNoTracking().AnyAsync(x => x.Id != attemptId && x.ConnectionFingerprint == connection && x.ProviderSessionId == session, ct))
            throw new SignaWorkflowException("OWNER_SESSION_ALREADY_CLAIMED");
    }

    private BusinessOwnerSignaStatusDto Status(Subject subject, BusinessOwnerSignaAttempt? attempt)
    {
        var factsAgree = true;
        if (attempt is not null && attempt.IsCurrent && !attempt.IsDeleted)
        {
            try
            {
                _identity.ValidateOwnerSnapshot(attempt, subject.Owner);
                factsAgree = attempt.BusinessSnapshotFingerprint == BusinessOwnerSignaCoordinationPolicy.BusinessFingerprint(subject.Application.BusinessProfile) &&
                    attempt.ProviderCustomerMappingId == subject.Mapping.Id &&
                    SignaKycWorkflowPolicy.SameProviderId(attempt.ProviderCustomerId, subject.Mapping.ProviderCustomerId) &&
                    attempt.ProviderOwnerId == subject.Owner.ProviderOwnerId;
            }
            catch (SignaWorkflowException) { factsAgree = false; }
        }
        return Status(subject.Application.Id, subject.Owner.Id, attempt, factsAgree);
    }

    private BusinessOwnerSignaStatusDto Status(Guid applicationId, Guid ownerId, BusinessOwnerSignaAttempt? attempt, bool factsAgree)
    {
        var enabled = _options.IsEnabled && _ownerOptions.IsEnabled;
        return new(applicationId, ownerId, attempt?.Id, attempt?.Revision,
            factsAgree || attempt is null || !attempt.IsCurrent ? BusinessOwnerSignaCoordinationPolicy.Stage(attempt) : "ReviewRequired", attempt?.SessionStatus?.ToString(),
            factsAgree && attempt is not null && BusinessOwnerSignaCoordinationPolicy.IsIdentityVerified(attempt), enabled,
            enabled && attempt is null,
            factsAgree && enabled && attempt is { IsCurrent: true, IsDeleted: false, CoordinationStatus: BusinessOwnerSignaCoordinationStatus.SessionBound,
                SessionStatus: SignaVerificationSessionStatus.AwaitingInput },
            enabled && attempt is { IsCurrent: true, IsDeleted: false, ProviderSessionId: not null } &&
                !BusinessOwnerSignaCoordinationPolicy.RequiresManualReview(attempt),
            attempt?.LastErrorCode is null && (factsAgree || attempt is null || !attempt.IsCurrent) ? attempt?.SafeRejectionReason
                : "Owner verification requires an update or further review. Contact support.",
            attempt?.HandoffRecordedAtUtc, attempt?.SessionExpiresAtUtc, attempt?.CompletedAtUtc, attempt?.LastReconciledAtUtc);
    }

    private void EnsureEnabled()
    {
        if (!_options.IsEnabled || !_ownerOptions.IsEnabled)
            throw new InvalidOperationException("Beneficial-owner Signa verification is not enabled.");
    }
    private DateTime NextReconcile() => DateTime.UtcNow.AddSeconds(Math.Clamp(_options.ReconciliationMinimumAgeSeconds, 5, 3600));
    private static void Touch(BusinessOwnerSignaAttempt attempt, Guid? actor = null)
    {
        attempt.Revision = checked(attempt.Revision + 1);
        attempt.LastUpdatedAt = DateTime.UtcNow;
        if (actor.HasValue) attempt.LastUpdatedByUserId = actor;
    }
    private static void Revision(BusinessOwnerSignaAttempt attempt, long expected)
    {
        if (expected <= 0 || attempt.Revision != expected) throw new InvalidOperationException("Owner verification changed. Refresh before saving.");
    }
    private static void EnsureAwaitingHandoff(BusinessOwnerSignaAttempt attempt)
    {
        if (attempt.ProviderSessionId is not null || attempt.CoordinationStatus is not
            (BusinessOwnerSignaCoordinationStatus.AwaitingProviderSession or BusinessOwnerSignaCoordinationStatus.HandoffRecorded))
            throw new InvalidOperationException("This owner verification already has a provider session or requires review.");
    }
    private static string Reason(string? value)
        => BusinessOwnerSignaCoordinationPolicy.OperatorReason(value);
    private void Audit(BusinessOwnerSignaAttempt attempt, Guid actor, string action, string? reason = null) =>
        _db.AuditLogs.Add(new AuditLog
        {
            UserId = actor, Category = "BusinessKyb", Action = action, EntityName = nameof(BusinessOwnerSignaAttempt), EntityId = attempt.Id.ToString("D"),
            MetadataJson = JsonSerializer.Serialize(new { attempt.BusinessKybApplicationId, attempt.BusinessBeneficialOwnerId, reason })
        });
    private static InvalidOperationException MissingAttempt() => new("Request owner verification before continuing.");
    private static InvalidOperationException Busy() => new("Owner verification is being updated. Refresh shortly.");
    private sealed record Subject(BusinessKybApplication Application, BusinessBeneficialOwner Owner, ProviderCustomer Mapping);
}

public static class BusinessOwnerSignaCoordinationPolicy
{
    public static bool CanRequest(IEnumerable<BusinessOwnerSignaAttempt> history)
    {
        var attempts = history.ToList();
        return !attempts.Any(x => x.IsCurrent || x.AmlStatus == "MATCH" ||
            x.SessionStatus == SignaVerificationSessionStatus.Rejected && x.RejectionType == "FINAL");
    }

    public static bool RequiresManualReview(BusinessOwnerSignaAttempt attempt) =>
        attempt.CoordinationStatus == BusinessOwnerSignaCoordinationStatus.ReviewRequired &&
        attempt.NextReconcileAtUtc is null && attempt.LastErrorCode is not null;

    public static bool RequiresReconciliation(SignaVerificationSessionStatus status) =>
        status == SignaVerificationSessionStatus.Approved || !SignaKycWorkflowPolicy.IsTerminal(status);

    public static bool IsIdentityVerified(BusinessOwnerSignaAttempt attempt) =>
        attempt.IsCurrent && !attempt.IsDeleted && attempt.CoordinationStatus == BusinessOwnerSignaCoordinationStatus.Verified &&
        attempt.SessionStatus == SignaVerificationSessionStatus.Approved && attempt.VerifiedAtUtc.HasValue &&
        attempt.CompletedAtUtc.HasValue && attempt.AmlStatus == "CLEAR" && attempt.LastErrorCode is null;

    public static void ValidateHistory(IEnumerable<BusinessOwnerSignaAttempt> history)
    {
        var attempts = history.ToList();
        if (attempts.Count(x => x.IsCurrent) > 1 || attempts.Any(x => x.IsCurrent && x.IsDeleted))
            throw new SignaWorkflowException("OWNER_RETAINED_HISTORY_REQUIRES_REVIEW");
        if (attempts.Any(x => x.AmlStatus == "MATCH" || x.SessionStatus == SignaVerificationSessionStatus.Rejected && x.RejectionType == "FINAL"))
            throw new SignaWorkflowException("OWNER_FINAL_VERIFICATION_REQUIRES_REVIEW");
    }

    public static string Stage(BusinessOwnerSignaAttempt? attempt)
    {
        if (attempt is null) return "NotRequested";
        if (attempt.IsDeleted) return "ReviewRequired";
        if (!attempt.IsCurrent || attempt.CoordinationStatus == BusinessOwnerSignaCoordinationStatus.Superseded) return "Superseded";
        if (attempt.CoordinationStatus == BusinessOwnerSignaCoordinationStatus.Verified)
            return IsIdentityVerified(attempt) ? "IdentityVerified" : "ReviewRequired";
        if (attempt.CoordinationStatus == BusinessOwnerSignaCoordinationStatus.ReviewRequired) return "ReviewRequired";
        return attempt.SessionStatus switch
        {
            SignaVerificationSessionStatus.AwaitingInput => "AwaitingInput",
            SignaVerificationSessionStatus.InReview => "InReview",
            SignaVerificationSessionStatus.Rejected => "Rejected",
            SignaVerificationSessionStatus.Expired => "Expired",
            SignaVerificationSessionStatus.Cancelled => "Cancelled",
            _ => "AwaitingProviderSession"
        };
    }

    public static bool IsWebhookSettled(BusinessOwnerSignaAttempt attempt)
    {
        if (attempt.OperationLeaseUntilUtc > DateTime.UtcNow || attempt.LastReconciledAtUtc is null || attempt.SessionStatus is not { } status ||
            !SignaKycWorkflowPolicy.IsTerminal(status) || attempt.NextReconcileAtUtc is not null) return false;
        if (attempt.AmlStatus == "MATCH" && attempt.ComplianceCaseId is null) return false;
        if (status == SignaVerificationSessionStatus.Approved)
            return IsIdentityVerified(attempt) ||
                attempt.CoordinationStatus == BusinessOwnerSignaCoordinationStatus.ReviewRequired &&
                attempt.LastErrorCode is "OWNER_IDENTITY_REQUIRES_REVIEW" or "OWNER_BINDING_CHANGED" or "OWNER_APPROVAL_REQUIRES_REVIEW";
        return (attempt.CoordinationStatus is BusinessOwnerSignaCoordinationStatus.Failed or BusinessOwnerSignaCoordinationStatus.ReviewRequired) &&
            (attempt.LastErrorCode is null || attempt.LastErrorCode == "OWNER_BINDING_CHANGED");
    }

    public static string ExternalReference(string? value)
    {
        value = value?.Trim();
        if (string.IsNullOrWhiteSpace(value) || value.Length > 150 || value.Any(x => !(char.IsAsciiLetterOrDigit(x) || x is '-' or '_' or '.')))
            throw new InvalidOperationException("Use a provider support reference containing letters, numbers, dots, underscores or hyphens.");
        return value;
    }

    public static string OperatorReason(string? value)
    {
        value = value?.Trim();
        if (string.IsNullOrWhiteSpace(value) || value.Length is < 5 or > 500 || value.Any(char.IsControl) ||
            value.Contains("://", StringComparison.Ordinal) || value.Contains("id.blaaiz.com", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("verification_link", StringComparison.OrdinalIgnoreCase) || value.Contains("access_token", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Use an operator reason of 5 to 500 characters without links or access credentials.");
        return value;
    }

    public static string BusinessFingerprint(BusinessProfile profile)
    {
        static string Text(string? value) => (value ?? "").Normalize(NormalizationForm.FormKC).Trim();
        var json = JsonSerializer.Serialize(new
        {
            profile.Id, profile.OwnerUserId, Name = Text(profile.BusinessName), TradingName = Text(profile.TradingName), Type = Text(profile.BusinessType), Scope = profile.KybScope,
            Registration = Text(profile.RegistrationNumber), Country = Text(profile.CountryCode).ToUpperInvariant(),
            Incorporated = profile.IncorporationDate?.Date, Tin = Text(profile.TaxIdentificationNumber),
            Address = Text(profile.AddressLine1), Address2 = Text(profile.AddressLine2), City = Text(profile.City),
            State = Text(profile.StateOrProvince), Postal = Text(profile.PostalCode)
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
    }
}
