using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KorridorX.Configuration;
using KorridorX.Data;
using KorridorX.Dtos.Compliance;
using KorridorX.Dtos.Providers;
using KorridorX.Models.Compliance;
using KorridorX.Models.Customers;
using KorridorX.Models.Enums;
using KorridorX.Models.Providers;
using KorridorX.Models.Lookups;
using KorridorX.Providers.Remittance.Blaaiz;
using KorridorX.Providers.Remittance.Blaaiz.Models;
using KorridorX.Services.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace KorridorX.Services.Compliance;

public sealed class SignaKycService : ISignaKycService
{
    private readonly AppDbContext _db;
    private readonly IBlaaizSignaClient _client;
    private readonly IProviderCustomerService _customers;
    private readonly IComplianceCaseService _cases;
    private readonly SignaOptions _options;
    private const int LeaseSeconds = 180;

    public SignaKycService(AppDbContext db, IBlaaizSignaClient client,
        IProviderCustomerService customers, IComplianceCaseService cases, IOptions<SignaOptions> options)
    {
        _db = db;
        _client = client;
        _customers = customers;
        _cases = cases;
        _options = options.Value;
    }

    public async Task<SignaKycStatusDto> StartOrResumeAsync(Guid userId, Guid applicationId, CancellationToken ct = default)
    {
        var application = await OwnedApplicationAsync(userId, applicationId, ct);
        if (HasApproval(application)) return await GetStatusAsync(userId, applicationId, ct);
        EnsureEnabled();
        EnsureBasicIdentity(application.KycProfile.CustomerProfile);
        var connection = _client.CaptureConnection();
        // A short profile lock serialises local attempt creation only. No HTTP is performed in this transaction.
        await using (var transaction = await _db.Database.BeginTransactionAsync(ct))
        {
            var lockKey = $"korridorx:signa-profile:{application.KycProfile.CustomerProfileId:D}";
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
            _db.ChangeTracker.Clear();
            application = await OwnedApplicationAsync(userId, applicationId, ct);
            if (HasApproval(application))
            {
                await transaction.CommitAsync(ct);
                return await GetStatusAsync(userId, applicationId, ct);
            }
            var history = await _db.SignaVerificationAttempts.AsNoTracking().Where(x =>
                x.CustomerProfileId == application.KycProfile.CustomerProfileId).ToListAsync(ct);
            SignaKycWorkflowPolicy.ValidateProfileHistory(history, applicationId);
            var current = await _db.SignaVerificationAttempts.SingleOrDefaultAsync(x =>
                x.KycApplicationId == applicationId && x.IsCurrent, ct);
            if (current?.IsDeleted == true)
                throw new InvalidOperationException("Retained verification history requires operations review before reuse.");
            if (current is not null && SignaKycWorkflowPolicy.CanStartNewAttempt(current))
            {
                if (current.OperationLeaseUntilUtc > DateTime.UtcNow)
                    throw new InvalidOperationException("Verification is being updated. Refresh shortly.");
                current.IsCurrent = false;
                current.Revision++;
                current.LastUpdatedAt = DateTime.UtcNow;
                await _db.SaveChangesAsync(ct);
                current = null;
            }
            if (current is null)
            {
                var id = Guid.NewGuid();
                var requirements = SignaKycWorkflowPolicy.Requirements(_options.RequireProofOfAddress);
                var reference = "kx-person-" + application.KycProfile.CustomerProfileId.ToString("N");
                var key = "kx-signa-" + id.ToString("N");
                var request = new BlaaizSignaCreateRequest
                {
                    CustomerReference = reference, IdempotencyKey = key, Requirements = requirements,
                    FulfilmentMode = "HOSTED", RedirectUrl = _options.RedirectUrl
                };
                var json = JsonSerializer.Serialize(request);
                var count = await _db.SignaVerificationAttempts.Where(x => x.KycApplicationId == applicationId)
                    .Select(x => (int?)x.AttemptNumber).MaxAsync(ct) ?? 0;
                current = new SignaVerificationAttempt
                {
                    Id = id, KycApplicationId = applicationId, CustomerProfileId = application.KycProfile.CustomerProfileId,
                    ConnectionFingerprint = connection.Fingerprint, ProviderBusinessId = connection.ProviderBusinessId,
                    CustomerReference = reference, IdempotencyKey = key, AttemptNumber = checked(count + 1),
                    RequirementsJson = JsonSerializer.Serialize(requirements), CreateRequestJson = json,
                    CreateRequestFingerprint = SignaKycWorkflowPolicy.Fingerprint(json),
                    NextReconcileAtUtc = DateTime.UtcNow, CreatedByUserId = userId
                };
                _db.SignaVerificationAttempts.Add(current);
                var trackedApplication = await _db.KycApplications.Include(x => x.KycProfile).ThenInclude(x => x.CustomerProfile)
                    .SingleAsync(x => x.Id == applicationId, ct);
                if (HasApproval(trackedApplication)) throw new SignaWorkflowException("APPROVAL_STATE_CHANGED");
                trackedApplication.Status = KycStatus.Pending;
                trackedApplication.ReviewNote = null;
                trackedApplication.ReviewedAt = null;
                trackedApplication.SubmittedAt = null;
                trackedApplication.KycProfile.Status = KycStatus.Pending;
                trackedApplication.KycProfile.SubmittedAt = null;
                trackedApplication.KycProfile.RejectedAt = null;
                trackedApplication.KycProfile.RejectionReason = null;
                trackedApplication.KycProfile.CustomerProfile.KycStatus = KycStatus.Pending;
                await _db.SaveChangesAsync(ct);
            }
            else if (current.ConnectionFingerprint != connection.Fingerprint || current.ProviderBusinessId != connection.ProviderBusinessId)
                throw new InvalidOperationException("Verification belongs to a different provider connection and needs operations review.");
            await transaction.CommitAsync(ct);
        }
        _db.ChangeTracker.Clear();
        var attempt = await CurrentAttemptAsync(applicationId, ct);
        if (attempt is not null) await ReconcileAttemptAsync(attempt.Id, ct);
        return await GetStatusAsync(userId, applicationId, ct);
    }

    public async Task<SignaKycStatusDto> GetStatusAsync(Guid userId, Guid applicationId, CancellationToken ct = default)
    {
        var application = await OwnedApplicationAsync(userId, applicationId, ct);
        var attempt = await CurrentAttemptAsync(applicationId, ct);
        var approved = IsApproved(application);
        var stage = approved ? "Approved" : HasApproval(application) ? "ApprovalStateRequiresReview" : SignaKycWorkflowPolicy.Stage(attempt, _options.AllowCustomerAssociation);
        var message = approved ? null : attempt?.SafeRejectionReason;
        if (!approved && attempt?.LastErrorCode is not null)
            message = "Verification needs an update or further review. Refresh shortly or contact support.";
        return new(applicationId, attempt?.Id, stage, attempt?.SessionStatus.ToString(), attempt?.AssociationStatus.ToString(),
            approved, _options.IsEnabled,
            !approved && _options.IsEnabled && attempt?.SessionStatus == SignaVerificationSessionStatus.AwaitingInput,
            !approved && _options.IsEnabled && attempt is not null && SignaKycWorkflowPolicy.CanStartNewAttempt(attempt),
            !approved && _options.IsEnabled && attempt is not null && !string.IsNullOrWhiteSpace(attempt.ProviderSessionId) &&
                !SignaKycWorkflowPolicy.IsTerminal(attempt.SessionStatus),
            message, attempt?.SessionExpiresAtUtc, attempt?.CompletedAtUtc, attempt?.LastReconciledAtUtc);
    }

    public async Task<SignaKycStatusDto> RefreshAsync(Guid userId, Guid applicationId, CancellationToken ct = default)
    {
        await OwnedApplicationAsync(userId, applicationId, ct);
        var attempt = await CurrentAttemptAsync(applicationId, ct);
        if (_options.IsEnabled && attempt is not null)
        {
            var now = DateTime.UtcNow;
            await _db.SignaVerificationAttempts.Where(x => x.Id == attempt.Id && x.IsCurrent && !x.IsDeleted &&
                (x.OperationLeaseUntilUtc == null || x.OperationLeaseUntilUtc <= now))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.NextReconcileAtUtc, now)
                    .SetProperty(x => x.Revision, x => x.Revision + 1), ct);
            await ReconcileAttemptAsync(attempt.Id, ct);
        }
        return await GetStatusAsync(userId, applicationId, ct);
    }

    public async Task<SignaKycLaunchDto> LaunchAsync(Guid userId, Guid applicationId, CancellationToken ct = default)
    {
        var application = await OwnedApplicationAsync(userId, applicationId, ct);
        if (HasApproval(application)) throw new InvalidOperationException("KYC already has approval history. Refresh its status.");
        EnsureEnabled();
        var attempt = await CurrentAttemptAsync(applicationId, ct)
            ?? throw new InvalidOperationException("Start verification before opening its capture page.");
        var owner = await ClaimAsync(attempt.Id, "launch", ct)
            ?? throw new InvalidOperationException("Verification is being updated. Refresh shortly.");
        try
        {
            attempt = await LeasedAttemptAsync(attempt.Id, owner, ct);
            EnsureConnection(attempt);
            if (attempt.SessionStatus != SignaVerificationSessionStatus.AwaitingInput || string.IsNullOrWhiteSpace(attempt.ProviderSessionId))
                throw new InvalidOperationException("This verification is not waiting for capture. Refresh its status.");
            await RenewAsync(attempt.Id, owner, ct);
            var link = await _client.IssueVerificationLinkAsync(attempt.ProviderSessionId, ct);
            if (!Uri.TryCreate(link.VerificationLink, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                !string.IsNullOrEmpty(uri.UserInfo) || link.LinkExpiresAt is null || link.LinkExpiresAt <= DateTime.UtcNow)
                throw new SignaWorkflowException("INVALID_LAUNCH_RESPONSE");
            attempt = await LeasedAttemptAsync(attempt.Id, owner, ct);
            attempt.VerificationLinkExpiresAtUtc = link.LinkExpiresAt;
            attempt.Revision++;
            await _db.SaveChangesAsync(ct);
            // A launch credential is returned to this owned request only, never persisted or logged.
            return new(applicationId, attempt.Id, link.VerificationLink, link.LinkExpiresAt);
        }
        finally { await ReleaseAsync(attempt.Id, owner, CancellationToken.None); }
    }

    public async Task<SignaKycStatusDto> CancelAsync(Guid userId, Guid applicationId, CancellationToken ct = default)
    {
        await OwnedApplicationAsync(userId, applicationId, ct);
        EnsureEnabled();
        var attempt = await CurrentAttemptAsync(applicationId, ct)
            ?? throw new InvalidOperationException("No verification is open.");
        var owner = await ClaimAsync(attempt.Id, "cancel", ct)
            ?? throw new InvalidOperationException("Verification is being updated. Refresh shortly.");
        try
        {
            attempt = await LeasedAttemptAsync(attempt.Id, owner, ct);
            EnsureConnection(attempt);
            if (SignaKycWorkflowPolicy.IsTerminal(attempt.SessionStatus)) return await GetStatusAsync(userId, applicationId, ct);
            if (string.IsNullOrWhiteSpace(attempt.ProviderSessionId))
                throw new InvalidOperationException("Verification setup is still being recovered. Refresh before cancelling.");
            await RenewAsync(attempt.Id, owner, ct);
            var session = await _client.CancelSessionAsync(attempt.ProviderSessionId, ct);
            await StoreSessionAsync(attempt.Id, owner, session, ct);
        }
        catch (BlaaizSignaException)
        {
            await StoreErrorAsync(attempt.Id, owner, "CANCELLATION_NEEDS_RECONCILIATION", true, ct);
        }
        finally { await ReleaseAsync(attempt.Id, owner, CancellationToken.None); }
        return await GetStatusAsync(userId, applicationId, ct);
    }

    public async Task ReconcileAttemptAsync(Guid attemptId, CancellationToken ct = default)
    {
        if (!_options.IsEnabled) return;
        var owner = await ClaimAsync(attemptId, "reconcile", ct);
        if (owner is null) return;
        try
        {
            var attempt = await LeasedAttemptAsync(attemptId, owner.Value, ct);
            if (attempt.NextReconcileAtUtc is { } next && next > DateTime.UtcNow) return;
            await ApplicationAsync(attempt, ct); // Reject a superseded owned application before any provider call.
            EnsureConnection(attempt);
            await RenewAsync(attemptId, owner.Value, ct);
            BlaaizSignaSession session;
            if (SignaKycWorkflowPolicy.NeedsCreateRecovery(attempt))
            {
                if (SignaKycWorkflowPolicy.Fingerprint(attempt.CreateRequestJson) != attempt.CreateRequestFingerprint)
                    throw new SignaWorkflowException("CREATE_REQUEST_CHANGED");
                // Unknown transport outcomes repeat this same immutable key/body, never a new create.
                session = await _client.CreateSessionAsync(attempt.CreateRequestJson, ct);
            }
            else session = await _client.GetSessionAsync(attempt.ProviderSessionId ?? throw new SignaWorkflowException("SESSION_ID_MISSING"), ct);
            await StoreSessionAsync(attemptId, owner.Value, session, ct);
            attempt = await LeasedAttemptAsync(attemptId, owner.Value, ct);
            if (attempt.AmlStatus == "MATCH")
            {
                await OpenAmlCaseAsync(attemptId, owner.Value, ct);
                return;
            }
            if (attempt.SessionStatus == SignaVerificationSessionStatus.Approved && _options.AllowCustomerAssociation)
                await AssociateApprovedAsync(attemptId, owner.Value, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await StoreErrorAsync(attemptId, owner.Value, "OPERATION_INTERRUPTED", true, CancellationToken.None);
            throw;
        }
        catch (BlaaizSignaException ex)
        {
            await StoreErrorAsync(attemptId, owner.Value,
                ex.OutcomeUnknown ? "PROVIDER_OUTCOME_UNCERTAIN" : "PROVIDER_REQUEST_REQUIRES_REVIEW", ex.OutcomeUnknown, ct);
        }
        catch (SignaWorkflowException ex)
        {
            await StoreErrorAsync(attemptId, owner.Value, ex.Code, ex.Code == "PAYMENT_CUSTOMER_STATUS_CHANGED", ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            await StoreErrorAsync(attemptId, owner.Value, "STATE_CHANGED", true, ct);
        }
        catch (Exception)
        {
            // Never retain provider payloads or applicant data through an arbitrary exception message.
            await StoreErrorAsync(attemptId, owner.Value, "RECONCILIATION_REQUIRES_REVIEW", true, ct);
        }
        finally { await ReleaseAsync(attemptId, owner.Value, CancellationToken.None); }
    }

    private async Task StoreSessionAsync(Guid id, Guid owner, BlaaizSignaSession session, CancellationToken ct)
    {
        var attempt = await LeasedAttemptAsync(id, owner, ct);
        SignaKycWorkflowPolicy.ValidateSession(attempt, session);
        var sessionId = Guid.Parse(session.Id).ToString("D");
        await using var bindingLease = await SignaSessionBindingLease.AcquireAsync(
            _db, attempt.ConnectionFingerprint, sessionId, ct);
        // Both attempt tables use this lease; archived evidence also owns its binding.
        if (await _db.BusinessOwnerSignaAttempts.AsNoTracking().AnyAsync(x =>
                x.ConnectionFingerprint == attempt.ConnectionFingerprint && x.ProviderSessionId == sessionId, ct))
            throw new InvalidOperationException("This verification session requires operations review.");
        attempt.ProviderSessionId = sessionId;
        attempt.ProviderBusinessId = Guid.Parse(session.BusinessId).ToString("D");
        attempt.SessionStatus = SignaKycWorkflowPolicy.ParseStatus(session.Status);
        attempt.SessionCreatedAtUtc = session.CreatedAt;
        attempt.SessionExpiresAtUtc = session.ExpiresAt;
        attempt.CompletedAtUtc = session.CompletedAt;
        attempt.VerificationLinkExpiresAtUtc = session.LinkExpiresAt ?? attempt.VerificationLinkExpiresAtUtc;
        attempt.AmlStatus = session.AmlScreening?.Status;
        attempt.AmlMatchTypesJson = JsonSerializer.Serialize(session.AmlScreening?.MatchTypes ?? []);
        attempt.RejectionType = session.Rejection?.Type;
        attempt.SafeRejectionReason = attempt.AmlStatus == "MATCH"
            ? "This verification could not be completed." : SignaKycWorkflowPolicy.UserReason(session.Rejection?.Reason);
        attempt.LastReconciledAtUtc = DateTime.UtcNow;
        if (attempt.AssociationStatus is not (SignaCustomerAssociationStatus.Failed or SignaCustomerAssociationStatus.Unknown or SignaCustomerAssociationStatus.Linking) &&
            !(attempt.AssociationStatus == SignaCustomerAssociationStatus.AwaitingProviderCustomer && attempt.AssociationStartedAtUtc.HasValue))
        {
            attempt.LastErrorCode = null;
            attempt.SafeLastError = null;
            attempt.RetryCount = 0;
        }
        attempt.NextReconcileAtUtc = SignaKycWorkflowPolicy.IsTerminal(attempt.SessionStatus)
            ? null : NextReconcile();
        if (attempt.SessionStatus == SignaVerificationSessionStatus.Approved &&
            attempt.AssociationStatus is not (SignaCustomerAssociationStatus.Linked or SignaCustomerAssociationStatus.AlreadyVerified))
        {
            if (attempt.AssociationStatus == SignaCustomerAssociationStatus.NotStarted)
                attempt.AssociationStatus = SignaCustomerAssociationStatus.Pending;
            if (_options.AllowCustomerAssociation && attempt.AssociationStatus != SignaCustomerAssociationStatus.Failed)
                attempt.NextReconcileAtUtc = NextReconcile();
        }
        attempt.Revision++;
        attempt.LastUpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        if (attempt.SessionStatus is SignaVerificationSessionStatus.InReview or SignaVerificationSessionStatus.Rejected or SignaVerificationSessionStatus.Expired)
            await ApplyNonApprovalAsync(id, owner, ct);
    }

    private async Task AssociateApprovedAsync(Guid id, Guid owner, CancellationToken ct)
    {
        var attempt = await LeasedAttemptAsync(id, owner, ct);
        if (attempt.AssociationStatus is SignaCustomerAssociationStatus.Linked or SignaCustomerAssociationStatus.AlreadyVerified) return;
        if (attempt.AssociationStatus == SignaCustomerAssociationStatus.Failed) return;
        await RenewAsync(id, owner, ct);
        var applicant = await _client.GetApplicantDataAsync(attempt.ProviderSessionId!, ct);
        var application = await ApplicationAsync(attempt, ct);
        var identity = SignaKycWorkflowPolicy.ValidateApplicant(attempt, application.KycProfile.CustomerProfile, applicant);
        var verifiedDocumentNumber = applicant.Document?.Number
            ?? throw new SignaWorkflowException("VERIFIED_IDENTITY_REQUIRES_REVIEW");
        var country = await _db.Countries.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Code == application.KycProfile.CustomerProfile.CountryCode && x.IsSupported, ct);
        // Residency selects our compliance jurisdiction. A passport's issuer or
        // nationality may differ and must never silently move that jurisdiction.
        SignaKycWorkflowPolicy.ValidateResidence(application.KycProfile.CustomerProfile, country);

        var profileId = attempt.CustomerProfileId;
        var mapping = await IndependentMappingAsync(profileId, ct);
        if (mapping is null)
        {
            if (attempt.AssociationStatus == SignaCustomerAssociationStatus.AwaitingProviderCustomer && attempt.AssociationStartedAtUtc.HasValue)
                throw new SignaWorkflowException("PAYMENT_CUSTOMER_BOOTSTRAP_REQUIRES_RECONCILIATION");
            if (!string.IsNullOrWhiteSpace(attempt.ProviderCustomerId) ||
                !string.IsNullOrWhiteSpace(application.ProviderApplicationId) ||
                !string.IsNullOrWhiteSpace(application.KycProfile.CustomerProfile.BlaaizCustomerId))
                throw new SignaWorkflowException("PAYMENT_CUSTOMER_MAPPING_REQUIRES_REVIEW");
            // Bootstrap through the current documented create flow using verified facts, not fabricated/nullable ID data.
            var userId = application.KycProfile.CustomerProfile.UserId;
            attempt = await LeasedAttemptAsync(id, owner, ct);
            attempt.AssociationStatus = SignaCustomerAssociationStatus.AwaitingProviderCustomer;
            attempt.AssociationStartedAtUtc = DateTime.UtcNow;
            attempt.Revision++;
            await _db.SaveChangesAsync(ct);
            await RenewAsync(id, owner, ct);
            _db.ChangeTracker.Clear();
            var created = await _customers.SyncMyCustomerAsync(userId,
                new SyncProviderCustomerRequestDto(identity.Type, verifiedDocumentNumber, identity.IssueDate, identity.ExpiryDate), ct);
            mapping = await IndependentMappingAsync(profileId, ct);
            if (mapping is null || mapping.ProviderCustomerId != created.ProviderCustomerId)
                throw new SignaWorkflowException("PAYMENT_CUSTOMER_BOOTSTRAP_REQUIRES_RECONCILIATION");
        }
        attempt = await LeasedAttemptAsync(id, owner, ct);
        if ((attempt.ProviderCustomerMappingId is { } mappingId && mappingId != mapping.Id) ||
            (!string.IsNullOrWhiteSpace(attempt.ProviderCustomerId) && attempt.ProviderCustomerId != mapping.ProviderCustomerId))
            throw new SignaWorkflowException("PAYMENT_CUSTOMER_BINDING_CHANGED");
        attempt.ProviderCustomerMappingId = mapping.Id;
        attempt.ProviderCustomerId = mapping.ProviderCustomerId;
        attempt.Revision++;
        await _db.SaveChangesAsync(ct);

        var statusSnapshot = new SignaPaymentCustomerReadSnapshot(mapping.Id, mapping.ProviderStatus,
            mapping.LastSyncedAt, mapping.LastUpdatedAt, DateTime.UtcNow);
        await RenewAsync(id, owner, ct);
        var customer = await _client.GetCustomerAsync(mapping.ProviderCustomerId, ct);
        ValidateCustomer(attempt, customer, false);
        var alreadyVerified = string.Equals(customer.VerificationStatus, "VERIFIED", StringComparison.OrdinalIgnoreCase);
        if (!alreadyVerified)
        {
            attempt = await LeasedAttemptAsync(id, owner, ct);
            // A prior POST may have succeeded while its response was lost. Do not blindly reuse a single-use session.
            if (attempt.AssociationStatus is SignaCustomerAssociationStatus.Unknown or SignaCustomerAssociationStatus.Linking)
                throw new SignaWorkflowException("ASSOCIATION_OUTCOME_NEEDS_RECONCILIATION");
            if (!string.Equals(customer.VerificationStatus, "PENDING", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(customer.VerificationStatus, "REJECTED", StringComparison.OrdinalIgnoreCase))
            {
                attempt.AssociationStatus = SignaCustomerAssociationStatus.AwaitingProviderCustomer;
                attempt.NextReconcileAtUtc = NextReconcile();
                attempt.Revision++;
                await _db.SaveChangesAsync(ct);
                return;
            }
            attempt.AssociationStatus = SignaCustomerAssociationStatus.Linking;
            attempt.AssociationStartedAtUtc = DateTime.UtcNow;
            attempt.Revision++;
            await _db.SaveChangesAsync(ct);
            await RenewAsync(id, owner, ct);
            customer = await _client.AssociateCustomerAsync(mapping.ProviderCustomerId, attempt.ProviderSessionId!, ct);
            ValidateCustomer(attempt, customer, true);
        }
        await ApplyApprovalAsync(id, owner, applicant, identity, statusSnapshot, alreadyVerified, ct);
    }

    private async Task ApplyApprovalAsync(Guid id, Guid owner, BlaaizSignaApplicantData applicant,
        SignaVerifiedIdentity identity, SignaPaymentCustomerReadSnapshot statusSnapshot, bool alreadyVerified, CancellationToken ct)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        var attempt = await LeasedAttemptAsync(id, owner, ct);
        var lockKey = $"korridorx:signa-profile:{attempt.CustomerProfileId:D}";
        await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
        _db.ChangeTracker.Clear();
        attempt = await LeasedAttemptAsync(id, owner, ct);
        var application = await ApplicationAsync(attempt, ct, true);
        SignaKycWorkflowPolicy.ValidateApplicant(attempt, application.KycProfile.CustomerProfile, applicant);
        var mapping = await _db.ProviderCustomers.SingleOrDefaultAsync(x =>
            x.Id == attempt.ProviderCustomerMappingId && x.CustomerProfileId == attempt.CustomerProfileId &&
            x.ProviderCode == ProviderCode.Blaaiz && x.BusinessProfileId == null && x.BusinessCustomerId == null && !x.IsDeleted, ct);
        if (mapping is null || mapping.ProviderCustomerId != attempt.ProviderCustomerId)
            throw new SignaWorkflowException("PAYMENT_CUSTOMER_BINDING_CHANGED");
        SignaKycWorkflowPolicy.ValidatePaymentCustomerReadSnapshot(statusSnapshot, mapping);
        var now = DateTime.UtcNow;
        mapping.ProviderStatus = "VERIFIED";
        mapping.LastSyncedAt = now;
        mapping.LastUpdatedAt = now;
        if (!IsApproved(application))
        {
            application.Status = KycStatus.Approved;
            application.ProviderApplicationId = mapping.ProviderCustomerId;
            application.IdentityType = identity.Type;
            application.IdentityNumberLastFour = applicant.Document!.Number![^4..];
            application.IdentityIssueDate = identity.IssueDate;
            application.IdentityExpiryDate = identity.ExpiryDate;
            application.SubmittedAt ??= attempt.SessionCreatedAtUtc ?? attempt.CreatedAt;
            application.ReviewedAt = attempt.CompletedAtUtc ?? now;
            application.ReviewNote = null;
            application.LastUpdatedAt = now;
            var kyc = application.KycProfile;
            kyc.Status = KycStatus.Approved;
            kyc.ProviderCode = "Blaaiz";
            kyc.ProviderKycId = mapping.ProviderCustomerId;
            kyc.ApprovedAt = application.ReviewedAt;
            kyc.RejectedAt = null;
            kyc.RejectionReason = null;
            kyc.LastUpdatedAt = now;
            var profile = kyc.CustomerProfile;
            profile.KycStatus = KycStatus.Approved;
            profile.KycApprovedAt = application.ReviewedAt;
            profile.BlaaizCustomerId = mapping.ProviderCustomerId;
            profile.LastUpdatedAt = now;
        }
        attempt.AssociationStatus = alreadyVerified ? SignaCustomerAssociationStatus.AlreadyVerified : SignaCustomerAssociationStatus.Linked;
        attempt.AssociatedAtUtc = now;
        attempt.NextReconcileAtUtc = null;
        attempt.LastErrorCode = null;
        attempt.SafeLastError = null;
        attempt.Revision++;
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task ApplyNonApprovalAsync(Guid id, Guid owner, CancellationToken ct)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        var attempt = await LeasedAttemptAsync(id, owner, ct);
        var lockKey = $"korridorx:signa-profile:{attempt.CustomerProfileId:D}";
        await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
        attempt = await LeasedAttemptAsync(id, owner, ct);
        var application = await ApplicationAsync(attempt, ct, true);
        if (HasApproval(application))
        {
            await transaction.CommitAsync(ct);
            return; // An old result cannot revoke independent/legacy approval.
        }
        var status = attempt.SessionStatus switch
        {
            SignaVerificationSessionStatus.InReview => KycStatus.UnderReview,
            SignaVerificationSessionStatus.Rejected => KycStatus.Rejected,
            SignaVerificationSessionStatus.Expired => KycStatus.Expired,
            _ => application.Status
        };
        application.Status = status;
        application.KycProfile.Status = status;
        application.KycProfile.CustomerProfile.KycStatus = status;
        if (status == KycStatus.UnderReview)
        {
            application.SubmittedAt ??= DateTime.UtcNow;
            application.KycProfile.SubmittedAt ??= application.SubmittedAt;
        }
        if (status == KycStatus.Rejected)
        {
            application.ReviewedAt = attempt.CompletedAtUtc;
            application.ReviewNote = attempt.SafeRejectionReason;
            application.KycProfile.RejectedAt = attempt.CompletedAtUtc;
            application.KycProfile.RejectionReason = attempt.SafeRejectionReason;
        }
        application.LastUpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task OpenAmlCaseAsync(Guid id, Guid owner, CancellationToken ct)
    {
        var attempt = await LeasedAttemptAsync(id, owner, ct);
        var reference = attempt.Id.ToString("N");
        var existing = await _db.ScreeningRecords.AsNoTracking().SingleOrDefaultAsync(x => x.ProviderCode == "BlaaizSigna" && x.ProviderReference == reference, ct);
        if (existing is not null)
        {
            var caseId = await _db.ComplianceCases.AsNoTracking().Where(x => x.ScreeningRecordId == existing.Id)
                .Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);
            if (caseId is null) throw new SignaWorkflowException("AML_CASE_REQUIRES_RECONCILIATION");
            attempt.ComplianceCaseId = caseId;
            attempt.Revision++;
            await _db.SaveChangesAsync(ct);
            return;
        }
        var application = await ApplicationAsync(attempt, ct);
        var profile = application.KycProfile.CustomerProfile;
        var record = new ScreeningRecord
        {
            CustomerProfileId = profile.Id, SubjectType = ScreeningSubjectType.Customer,
            Reason = ScreeningReason.Onboarding, Status = ScreeningStatus.PotentialMatch,
            ProviderCode = "BlaaizSigna", ProviderReference = reference, IsBlocking = true,
            SubjectName = (profile.FirstName + " " + profile.LastName).Trim(),
            CountryCode = profile.CountryCode, DateOfBirth = profile.DateOfBirth,
            ScreenedAt = attempt.CompletedAtUtc ?? DateTime.UtcNow,
            ResultJson = JsonSerializer.Serialize(new { session_id = attempt.ProviderSessionId, status = "MATCH", match_types = JsonSerializer.Deserialize<string[]>(attempt.AmlMatchTypesJson) })
        };
        _db.ScreeningRecords.Add(record);
        var complianceCase = await _cases.OpenScreeningCaseAsync(record, null, ct);
        attempt.ComplianceCaseId = complianceCase.Id;
        attempt.Revision++;
        await _db.SaveChangesAsync(ct);
    }

    private async Task<ProviderCustomer?> IndependentMappingAsync(Guid profileId, CancellationToken ct)
    {
        var mappings = await _db.ProviderCustomers.AsNoTracking().Where(x => x.CustomerProfileId == profileId &&
            x.ProviderCode == ProviderCode.Blaaiz && !x.IsDeleted).ToListAsync(ct);
        if (mappings.Count > 1 || mappings.Any(x => x.BusinessProfileId != null || x.BusinessCustomerId != null))
            throw new SignaWorkflowException("PAYMENT_CUSTOMER_MAPPING_REQUIRES_REVIEW");
        var mapping = mappings.SingleOrDefault();
        if (mapping is not null && string.IsNullOrWhiteSpace(mapping.ProviderCustomerId))
            throw new SignaWorkflowException("PAYMENT_CUSTOMER_MAPPING_REQUIRES_REVIEW");
        return mapping;
    }

    private async Task<KycApplication> OwnedApplicationAsync(Guid userId, Guid applicationId, CancellationToken ct)
    {
        var application = await _db.KycApplications.AsNoTracking()
            .Include(x => x.KycProfile).ThenInclude(x => x.CustomerProfile).ThenInclude(x => x.User)
            .SingleOrDefaultAsync(x => x.Id == applicationId && !x.IsDeleted && !x.KycProfile.IsDeleted &&
                !x.KycProfile.CustomerProfile.IsDeleted && x.KycProfile.CustomerProfile.UserId == userId &&
                x.KycProfile.CustomerProfile.CustomerType == CustomerType.Individual, ct)
            ?? throw new InvalidOperationException("Individual KYC application not found.");
        var latestId = await _db.KycApplications.AsNoTracking().Where(x => x.KycProfileId == application.KycProfileId && !x.IsDeleted)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Select(x => x.Id).FirstAsync(ct);
        if (latestId != applicationId)
            throw new InvalidOperationException("Use the current individual KYC application.");
        return application;
    }

    private async Task<KycApplication> ApplicationAsync(SignaVerificationAttempt attempt, CancellationToken ct, bool tracking = false)
    {
        IQueryable<KycApplication> query = _db.KycApplications.Include(x => x.KycProfile).ThenInclude(x => x.CustomerProfile);
        if (!tracking) query = query.AsNoTracking();
        var application = await query.SingleOrDefaultAsync(x => x.Id == attempt.KycApplicationId && !x.IsDeleted &&
            !x.KycProfile.IsDeleted && x.KycProfile.CustomerProfileId == attempt.CustomerProfileId &&
            !x.KycProfile.CustomerProfile.IsDeleted && x.KycProfile.CustomerProfile.CustomerType == CustomerType.Individual, ct)
            ?? throw new SignaWorkflowException("SUBJECT_BINDING_CHANGED");
        var latestId = await _db.KycApplications.AsNoTracking().Where(x => x.KycProfileId == application.KycProfileId && !x.IsDeleted)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Select(x => x.Id).FirstAsync(ct);
        if (latestId != application.Id) throw new SignaWorkflowException("ATTEMPT_SUPERSEDED");
        return application;
    }

    private Task<SignaVerificationAttempt?> CurrentAttemptAsync(Guid applicationId, CancellationToken ct) =>
        _db.SignaVerificationAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.KycApplicationId == applicationId && x.IsCurrent && !x.IsDeleted, ct);

    private async Task<Guid?> ClaimAsync(Guid id, string purpose, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var now = DateTime.UtcNow;
        var owner = Guid.NewGuid();
        var changed = await _db.SignaVerificationAttempts.Where(x => x.Id == id && x.IsCurrent && !x.IsDeleted &&
            (x.OperationLeaseUntilUtc == null || x.OperationLeaseUntilUtc <= now))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.OperationLeaseOwner, owner)
                .SetProperty(x => x.OperationLeaseUntilUtc, now.AddSeconds(LeaseSeconds))
                .SetProperty(x => x.OperationLeasePurpose, purpose).SetProperty(x => x.Revision, x => x.Revision + 1), ct);
        return changed == 1 ? owner : null;
    }

    private async Task<SignaVerificationAttempt> LeasedAttemptAsync(Guid id, Guid owner, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var now = DateTime.UtcNow;
        return await _db.SignaVerificationAttempts.SingleOrDefaultAsync(x => x.Id == id && x.IsCurrent && !x.IsDeleted &&
            x.OperationLeaseOwner == owner && x.OperationLeaseUntilUtc > now, ct)
            ?? throw new SignaWorkflowException("ATTEMPT_LEASE_CHANGED");
    }

    private async Task RenewAsync(Guid id, Guid owner, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var count = await _db.SignaVerificationAttempts.Where(x => x.Id == id && x.IsCurrent && !x.IsDeleted &&
            x.OperationLeaseOwner == owner && x.OperationLeaseUntilUtc > now)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.OperationLeaseUntilUtc, now.AddSeconds(LeaseSeconds))
                .SetProperty(x => x.Revision, x => x.Revision + 1), ct);
        if (count != 1) throw new SignaWorkflowException("ATTEMPT_LEASE_CHANGED");
        _db.ChangeTracker.Clear();
    }

    private async Task ReleaseAsync(Guid id, Guid owner, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        await _db.SignaVerificationAttempts.Where(x => x.Id == id && x.OperationLeaseOwner == owner)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.OperationLeaseOwner, (Guid?)null)
                .SetProperty(x => x.OperationLeaseUntilUtc, (DateTime?)null).SetProperty(x => x.OperationLeasePurpose, (string?)null)
                .SetProperty(x => x.Revision, x => x.Revision + 1), ct);
    }

    private async Task StoreErrorAsync(Guid id, Guid owner, string code, bool uncertain, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var attempt = await _db.SignaVerificationAttempts.SingleOrDefaultAsync(x => x.Id == id && x.IsCurrent &&
            !x.IsDeleted && x.OperationLeaseOwner == owner, ct);
        if (attempt is null) return;
        if (string.IsNullOrWhiteSpace(attempt.ProviderSessionId) && uncertain)
            attempt.SessionStatus = SignaVerificationSessionStatus.CreationUnknown;
        if (attempt.AssociationStatus == SignaCustomerAssociationStatus.Linking)
            attempt.AssociationStatus = uncertain ? SignaCustomerAssociationStatus.Unknown : SignaCustomerAssociationStatus.Failed;
        attempt.LastErrorCode = code;
        attempt.SafeLastError = "Verification processing requires reconciliation or restricted operations review.";
        attempt.RetryCount++;
        attempt.NextReconcileAtUtc = uncertain ? DateTime.UtcNow.AddSeconds(Math.Min(1800, 30 * (1 << Math.Min(6, attempt.RetryCount)))) : null;
        attempt.Revision++;
        attempt.LastUpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    private void EnsureConnection(SignaVerificationAttempt attempt)
    {
        var connection = _client.CaptureConnection();
        if (attempt.ConnectionFingerprint != connection.Fingerprint || attempt.ProviderBusinessId != connection.ProviderBusinessId)
            throw new SignaWorkflowException("PROVIDER_CONNECTION_CHANGED");
    }
    private void EnsureEnabled()
    {
        if (!_options.IsEnabled) throw new InvalidOperationException("Hosted identity verification is not enabled. Continue through the current supported KYC process.");
    }
    private DateTime NextReconcile() => DateTime.UtcNow.AddSeconds(Math.Max(30, _options.ReconciliationMinimumAgeSeconds));
    private static bool HasApproval(KycApplication application) => application.Status == KycStatus.Approved ||
        application.KycProfile.Status == KycStatus.Approved || application.KycProfile.CustomerProfile.KycStatus == KycStatus.Approved;
    private static bool IsApproved(KycApplication application) => application.Status == KycStatus.Approved &&
        application.KycProfile.Status == KycStatus.Approved && application.KycProfile.CustomerProfile.KycStatus == KycStatus.Approved;
    private static void EnsureBasicIdentity(CustomerProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.FirstName) || string.IsNullOrWhiteSpace(profile.LastName) ||
            profile.DateOfBirth is null || string.IsNullOrWhiteSpace(profile.CountryCode))
            throw new InvalidOperationException("Complete your legal name, date of birth and country before verification.");
    }
    private static void ValidateCustomer(SignaVerificationAttempt attempt, BlaaizSignaCustomer customer, bool requireVerified)
    {
        if (!SignaKycWorkflowPolicy.SameProviderId(customer.Id, attempt.ProviderCustomerId) || !string.Equals(customer.Type, "individual", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(customer.BusinessId) && !SignaKycWorkflowPolicy.SameProviderId(customer.BusinessId, attempt.ProviderBusinessId)) ||
            requireVerified && !string.Equals(customer.VerificationStatus, "VERIFIED", StringComparison.OrdinalIgnoreCase))
            throw new SignaWorkflowException("PROVIDER_CUSTOMER_RESPONSE_MISMATCH");
    }
}

internal sealed class SignaWorkflowException(string code) : InvalidOperationException("Verification requires restricted review.")
{
    public string Code { get; } = code;
}

public sealed record SignaVerifiedIdentity(string Type, DateTime? IssueDate, DateTime ExpiryDate);

public sealed record SignaPaymentCustomerReadSnapshot(Guid MappingId, string? ProviderStatus,
    DateTime? LastSyncedAtUtc, DateTime? LastUpdatedAtUtc, DateTime ReadStartedAtUtc);

public static class SignaKycWorkflowPolicy
{
    public static void ValidatePaymentCustomerReadSnapshot(SignaPaymentCustomerReadSnapshot snapshot, ProviderCustomer current)
    {
        if (current.Id != snapshot.MappingId) throw new SignaWorkflowException("PAYMENT_CUSTOMER_BINDING_CHANGED");
        // The persisted version is authoritative for ordering, rather than guessing
        // when a concurrent webhook transaction committed from its event timestamp.
        if (!string.Equals(current.ProviderStatus, "VERIFIED", StringComparison.OrdinalIgnoreCase) &&
            (!string.Equals(current.ProviderStatus, snapshot.ProviderStatus, StringComparison.OrdinalIgnoreCase) ||
             current.LastSyncedAt != snapshot.LastSyncedAtUtc || current.LastUpdatedAt != snapshot.LastUpdatedAtUtc))
            throw new SignaWorkflowException("PAYMENT_CUSTOMER_STATUS_CHANGED");
    }
    public static bool SameProviderId(string? left, string? right) => Guid.TryParse(left, out var first) &&
        Guid.TryParse(right, out var second) && first == second;
    public static bool NeedsCreateRecovery(SignaVerificationAttempt attempt) => string.IsNullOrWhiteSpace(attempt.ProviderSessionId) ||
        attempt.SessionStatus == SignaVerificationSessionStatus.Created;
    public static void ValidateProfileHistory(IEnumerable<SignaVerificationAttempt> history, Guid applicationId)
    {
        var attempts = history.ToArray();
        if (attempts.Any(x => x.SessionStatus == SignaVerificationSessionStatus.Rejected &&
            (x.RejectionType == "FINAL" || x.AmlStatus == "MATCH")))
            throw new SignaWorkflowException("FINAL_VERIFICATION_REQUIRES_OPERATIONS_REVIEW");
        var current = attempts.Where(x => x.IsCurrent).ToArray();
        if (current.Length > 1 || current.Any(x => x.IsDeleted || x.KycApplicationId != applicationId))
            throw new SignaWorkflowException("RETAINED_OR_OTHER_APPLICATION_VERIFICATION_REQUIRES_REVIEW");
    }
    public static string[] Requirements(bool proofOfAddress) => proofOfAddress
        ? ["DOCUMENTS", "SELFIE", "FACE_MATCH", "AML_SCREENING", "PROOF_OF_ADDRESS"]
        : ["DOCUMENTS", "SELFIE", "FACE_MATCH", "AML_SCREENING"];
    public static string Fingerprint(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    public static bool IsTerminal(SignaVerificationSessionStatus status) => status is SignaVerificationSessionStatus.Approved or
        SignaVerificationSessionStatus.Rejected or SignaVerificationSessionStatus.Expired or SignaVerificationSessionStatus.Cancelled;
    public static bool CanStartNewAttempt(SignaVerificationAttempt attempt) => attempt.SessionStatus is
        SignaVerificationSessionStatus.Expired or SignaVerificationSessionStatus.Cancelled ||
        attempt.SessionStatus == SignaVerificationSessionStatus.Rejected && attempt.RejectionType == "RETRYABLE" && attempt.AmlStatus != "MATCH";
    public static SignaVerificationSessionStatus ParseStatus(string status) => status switch
    {
        "CREATED" => SignaVerificationSessionStatus.Created,
        "AWAITING_INPUT" => SignaVerificationSessionStatus.AwaitingInput,
        "IN_REVIEW" => SignaVerificationSessionStatus.InReview,
        "APPROVED" => SignaVerificationSessionStatus.Approved,
        "REJECTED" => SignaVerificationSessionStatus.Rejected,
        "EXPIRED" => SignaVerificationSessionStatus.Expired,
        "CANCELLED" => SignaVerificationSessionStatus.Cancelled,
        _ => throw new SignaWorkflowException("UNSUPPORTED_SESSION_STATUS")
    };
    public static void ValidateSessionBinding(SignaVerificationAttempt attempt, BlaaizSignaSession session)
    {
        var requested = JsonSerializer.Deserialize<string[]>(attempt.RequirementsJson) ?? [];
        if (!Guid.TryParse(session.Id, out _) || !SameProviderId(session.BusinessId, attempt.ProviderBusinessId) ||
            session.CustomerReference != attempt.CustomerReference || session.FulfilmentMode != "HOSTED" ||
            !string.IsNullOrWhiteSpace(attempt.ProviderSessionId) && !SameProviderId(session.Id, attempt.ProviderSessionId) ||
            session.Requirements.Length != session.Requirements.Distinct(StringComparer.Ordinal).Count() ||
            !requested.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(session.Requirements.OrderBy(x => x, StringComparer.Ordinal)) ||
            Requirements(false).Any(x => !requested.Contains(x, StringComparer.Ordinal)))
            throw new SignaWorkflowException("SESSION_RESPONSE_BINDING_MISMATCH");
        var status = ParseStatus(session.Status);
        if (IsTerminal(attempt.SessionStatus) && attempt.SessionStatus != status)
            throw new SignaWorkflowException("TERMINAL_SESSION_CHANGED");
    }
    public static void ValidateSession(SignaVerificationAttempt attempt, BlaaizSignaSession session)
    {
        ValidateSessionBinding(attempt, session);
        if (ParseStatus(session.Status) == SignaVerificationSessionStatus.Approved &&
            (session.AmlScreening?.Status != "CLEAR" || session.CompletedAt is null))
            throw new SignaWorkflowException("APPROVAL_REQUIREMENTS_NOT_SATISFIED");
    }
    public static SignaVerifiedIdentity ValidateApplicant(SignaVerificationAttempt attempt, CustomerProfile profile, BlaaizSignaApplicantData applicant)
    {
        if (!SameProviderId(applicant.SessionId, attempt.ProviderSessionId) || applicant.Document is null ||
            !NameAgrees(profile.FirstName, applicant) || !NameAgrees(profile.LastName, applicant) ||
            !TryDate(applicant.DateOfBirth, out var dob) || profile.DateOfBirth?.Date != dob.Date ||
            string.IsNullOrWhiteSpace(applicant.Document.Number) || applicant.Document.Number.Length < 4 ||
            !TryDate(applicant.Document.ExpiryDate, out var expiry) || expiry.Date <= DateTime.UtcNow.Date)
            throw new SignaWorkflowException("VERIFIED_IDENTITY_REQUIRES_REVIEW");
        var type = applicant.Document.Type?.ToUpperInvariant() switch
        {
            "PASSPORT" => "passport",
            "DRIVERS_LICENSE" or "DRIVING_LICENCE" or "DRIVING_LICENSE" or "DRIVER_LICENSE" => "drivers_license",
            "RESIDENT_PERMIT" or "RESIDENCE_PERMIT" => "resident_permit",
            _ => throw new SignaWorkflowException("VERIFIED_DOCUMENT_TYPE_NOT_SUPPORTED")
        };
        DateTime? issue = TryDate(applicant.Document.IssueDate, out var issueDate) ? issueDate : null;
        return new(type, issue, expiry);
    }
    public static bool NameAgrees(string expected, BlaaizSignaApplicantData applicant)
    {
        static string[] Tokens(string? value) => (value ?? "").Normalize(NormalizationForm.FormKC)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var verified = Tokens(string.Join(" ", new[] { applicant.FirstName, applicant.MiddleName, applicant.LastName }));
        var names = Tokens(expected);
        return names.Length > 0 && names.All(name => verified.Contains(name, StringComparer.OrdinalIgnoreCase));
    }
    public static void ValidateResidence(CustomerProfile profile, Country? country)
    {
        if (country is null || !country.IsSupported ||
            !string.Equals(country.Code, profile.CountryCode, StringComparison.OrdinalIgnoreCase))
            throw new SignaWorkflowException("RESIDENCE_COUNTRY_REQUIRES_REVIEW");
    }
    private static bool TryDate(string? value, out DateTime date)
    {
        var parsed = DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
        if (parsed) date = DateTime.SpecifyKind(date.Date, DateTimeKind.Utc);
        return parsed;
    }
    public static string? UserReason(string? reason) => string.IsNullOrWhiteSpace(reason) ? null :
        new string(reason.Where(x => !char.IsControl(x)).Take(1000).ToArray()).Trim();
    public static string Stage(SignaVerificationAttempt? attempt, bool associationEnabled)
    {
        if (attempt is null) return "NotStarted";
        if (attempt.SessionStatus == SignaVerificationSessionStatus.Approved)
        {
            if (attempt.AssociationStatus is SignaCustomerAssociationStatus.Linked or SignaCustomerAssociationStatus.AlreadyVerified) return "Approved";
            if (!associationEnabled) return "IdentityApprovedAwaitingAssociation";
            if (attempt.AssociationStatus == SignaCustomerAssociationStatus.AwaitingProviderCustomer) return "IdentityApprovedAwaitingProviderCustomer";
            if (attempt.AssociationStatus is SignaCustomerAssociationStatus.Failed or SignaCustomerAssociationStatus.Unknown) return "AssociationRequiresReview";
            return "IdentityApprovedAssociating";
        }
        return attempt.SessionStatus.ToString();
    }
}
