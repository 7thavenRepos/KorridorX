using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KorridorX.Configuration;
using KorridorX.Data;
using KorridorX.Models.Compliance;
using KorridorX.Models.Enums;
using KorridorX.Models.Webhooks;
using KorridorX.Providers.Remittance.Blaaiz;
using KorridorX.Services.Compliance;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace KorridorX.Services.Webhooks;

public sealed class SignaWebhookService : ISignaWebhookService
{
    public const int MaximumPayloadBytes = 64 * 1024;
    private const string EventKeyPrefix = "signa:";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly AppDbContext _db;
    private readonly SignaOptions _signa;
    private readonly BlaaizOptions _blaaiz;
    private readonly IBlaaizSignaClient _client;
    private readonly ISignaKycService _kyc;
    private readonly IBusinessOwnerSignaService? _owners;
    private readonly BusinessOwnerSignaOptions _ownerOptions;

    public SignaWebhookService(
        AppDbContext db,
        IOptions<SignaOptions> signa,
        IOptions<BlaaizOptions> blaaiz,
        IBlaaizSignaClient client,
        ISignaKycService kyc,
        IBusinessOwnerSignaService? owners = null,
        IOptions<BusinessOwnerSignaOptions>? ownerOptions = null)
    {
        _db = db;
        _signa = signa.Value;
        _blaaiz = blaaiz.Value;
        _client = client;
        _kyc = kyc;
        _owners = owners;
        _ownerOptions = ownerOptions?.Value ?? new BusinessOwnerSignaOptions();
    }

    public async Task<BlaaizWebhookResult> EnqueueAsync(
        byte[] rawPayload,
        string? signature,
        string? timestamp,
        CancellationToken ct = default)
    {
        EnsureEnabled();
        if (rawPayload is null || rawPayload.Length is 0 or > MaximumPayloadBytes)
            throw InvalidPayload();
        if (_blaaiz.WebhookTimestampToleranceMinutes is < 1 or > 5 ||
            !BlaaizSignaWebhookSignature.IsValid(rawPayload, signature, timestamp,
                _blaaiz.WebhookSigningSecret,
                TimeSpan.FromMinutes(_blaaiz.WebhookTimestampToleranceMinutes), DateTimeOffset.UtcNow))
        {
            throw new UnauthorizedAccessException("Invalid Signa webhook authentication.");
        }

        var notification = ParseNotification(rawPayload);
        var fingerprint = CaptureFingerprint(notification.BusinessId);
        var eventId = CreateEventId(fingerprint, notification);
        var existing = await FindReceiptAsync(eventId, ct);
        if (existing is not null)
            return DuplicateResult(existing, notification);

        var receipt = new WebhookEvent
        {
            ProviderCode = ProviderCode.Blaaiz,
            ProviderEventId = eventId,
            EventType = notification.EventType,
            SignatureHeader = signature,
            TimestampHeader = timestamp,
            // Strict UTF-8 decoding preserves the already authenticated bytes;
            // this is restricted receipt evidence, never a customer DTO/log.
            RawPayloadJson = StrictUtf8.GetString(rawPayload),
            ProcessingStatus = WebhookProcessingStatus.Pending,
            ReceivedAt = DateTime.UtcNow
        };
        _db.WebhookEvents.Add(receipt);
        try
        {
            // The durable receipt is the queue. Do not acknowledge before save.
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            _db.Entry(receipt).State = EntityState.Detached;
            existing = await FindReceiptAsync(eventId, ct);
            if (existing is null)
                throw;
            return DuplicateResult(existing, notification);
        }

        return Result(receipt, false);
    }

    public async Task<int> ProcessPendingAsync(int batchSize, CancellationToken ct = default)
    {
        if (!_signa.IsEnabled || !_blaaiz.IsEnabled)
            return 0;
        // Fail closed on a changed/invalid business or connection configuration.
        var fingerprint = CaptureFingerprint(CanonicalUuid(_signa.ProviderBusinessId));
        var now = DateTime.UtcNow;
        var staleBefore = now.AddMinutes(-10);
        var retryBefore = now.AddSeconds(-30);

        // A crash after claiming must not strand a durable receipt forever.
        await _db.WebhookEvents.Where(x => !x.IsDeleted && x.ProviderCode == ProviderCode.Blaaiz &&
                x.ProviderEventId != null && x.ProviderEventId.StartsWith(EventKeyPrefix) &&
                x.ProcessingStatus == WebhookProcessingStatus.Processing &&
                (x.LastUpdatedAt ?? x.ReceivedAt) < staleBefore)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.ProcessingStatus, WebhookProcessingStatus.Pending)
                .SetProperty(x => x.LastUpdatedAt, now)
                .SetProperty(x => x.ErrorMessage, "Signa receipt processing will be retried."), ct);

        await _db.WebhookProcessingAttempts.Where(x => x.Status == WebhookProcessingStatus.Processing &&
                x.StartedAt < staleBefore && !x.WebhookEvent.IsDeleted &&
                x.WebhookEvent.ProviderCode == ProviderCode.Blaaiz &&
                x.WebhookEvent.ProviderEventId != null && x.WebhookEvent.ProviderEventId.StartsWith(EventKeyPrefix) &&
                x.WebhookEvent.ProcessingStatus == WebhookProcessingStatus.Pending)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, WebhookProcessingStatus.Pending)
                .SetProperty(x => x.FinishedAt, now)
                .SetProperty(x => x.ErrorMessage, "Signa receipt processing will be retried."), ct);

        // Rotate unmatched/busy receipts behind less recently attempted work.
        // A new receipt is eligible immediately; retries wait at least 30 sec.
        var candidates = await _db.WebhookEvents.AsNoTracking()
            .Where(x => !x.IsDeleted && x.ProviderCode == ProviderCode.Blaaiz &&
                x.ProviderEventId != null && x.ProviderEventId.StartsWith(EventKeyPrefix) &&
                x.ProcessingStatus == WebhookProcessingStatus.Pending)
            .Select(x => new
            {
                x.Id,
                x.ReceivedAt,
                LastStartedAt = _db.WebhookProcessingAttempts.Where(a => a.WebhookEventId == x.Id)
                    .Max(a => (DateTime?)a.StartedAt)
            })
            .Where(x => x.LastStartedAt == null || x.LastStartedAt <= retryBefore)
            .OrderBy(x => x.LastStartedAt ?? DateTime.MinValue)
            .ThenBy(x => x.ReceivedAt)
            .Take(Math.Clamp(batchSize, 1, 250))
            .Select(x => x.Id)
            .ToListAsync(ct);

        var finished = 0;
        foreach (var receiptId in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var claim = await ClaimAsync(receiptId, ct);
            if (claim is null)
                continue;

            var outcome = WebhookProcessingStatus.Pending;
            string? safeError = null;
            try
            {
                var receipt = await _db.WebhookEvents.AsNoTracking().SingleAsync(x => x.Id == receiptId, ct);
                var notification = ParseNotification(StrictUtf8.GetBytes(receipt.RawPayloadJson));
                if (notification.BusinessId != CanonicalUuid(_signa.ProviderBusinessId) ||
                    receipt.ProviderEventId != CreateEventId(fingerprint, notification))
                {
                    safeError = "Signa receipt is awaiting matching connection configuration.";
                }
                else
                {
                    // Session ownership is checked across both retained tables,
                    // before reference matching. A session bound twice must not
                    // be routed merely because one row has the supplied reference.
                    var individuals = await _db.SignaVerificationAttempts.IgnoreQueryFilters().AsNoTracking()
                        .Where(x => x.ProviderCode == ProviderCode.Blaaiz &&
                            x.ConnectionFingerprint == fingerprint &&
                            x.ProviderSessionId != null && x.ProviderSessionId.ToLower() == notification.SessionId)
                        .Take(2).ToListAsync(ct);
                    var owners = await _db.BusinessOwnerSignaAttempts.IgnoreQueryFilters().AsNoTracking()
                        .Where(x => x.ProviderCode == ProviderCode.Blaaiz &&
                            x.ConnectionFingerprint == fingerprint &&
                            x.ProviderSessionId != null && x.ProviderSessionId.ToLower() == notification.SessionId)
                        .Take(2).ToListAsync(ct);
                    var candidatesForSession = individuals.Select(x => new SignaWebhookBindingCandidate(
                            x.Id, SignaWebhookRecipientKind.Individual, x.ProviderBusinessId,
                            x.CustomerReference, x.IsCurrent, x.IsDeleted))
                        .Concat(owners.Select(x => new SignaWebhookBindingCandidate(
                            x.Id, SignaWebhookRecipientKind.BusinessOwner, x.ProviderBusinessId,
                            x.CustomerReference, x.IsCurrent, x.IsDeleted))).ToArray();
                    var recipient = ResolveRecipient(notification, candidatesForSession);
                    switch (recipient.Kind)
                    {
                        case SignaWebhookRecipientKind.Stale:
                            outcome = WebhookProcessingStatus.Ignored;
                            break;
                        case SignaWebhookRecipientKind.Individual:
                            // Individual semantics and payment association remain
                            // exclusively owned by the established M04 service.
                            await _kyc.ReconcileAttemptAsync(recipient.AttemptId!.Value, ct);
                            _db.ChangeTracker.Clear();
                            var individual = await _db.SignaVerificationAttempts.AsNoTracking()
                                .SingleAsync(x => x.Id == recipient.AttemptId.Value, ct);
                            if (!individual.IsCurrent || individual.IsDeleted)
                                outcome = WebhookProcessingStatus.Ignored;
                            else if (!HasLiveLease(individual) && individual.LastErrorCode is null && HasSettledOutcome(individual))
                                outcome = WebhookProcessingStatus.Processed;
                            else
                                safeError = "Signa verification reconciliation is pending.";
                            break;
                        case SignaWebhookRecipientKind.BusinessOwner:
                            if (!_ownerOptions.IsEnabled || _owners is null)
                            {
                                safeError = "Beneficial-owner verification reconciliation is awaiting enablement.";
                                break;
                            }
                            // This path has no individual/customer approval or
                            // company KYB state writes. It only requests owner GET
                            // reconciliation using the already persisted attempt.
                            await _owners.ReconcileAttemptAsync(recipient.AttemptId!.Value, ct);
                            _db.ChangeTracker.Clear();
                            var owner = await _db.BusinessOwnerSignaAttempts.AsNoTracking()
                                .SingleAsync(x => x.Id == recipient.AttemptId.Value, ct);
                            if (!owner.IsCurrent || owner.IsDeleted)
                                outcome = WebhookProcessingStatus.Ignored;
                            else if (BusinessOwnerSignaCoordinationPolicy.IsWebhookSettled(owner))
                                outcome = WebhookProcessingStatus.Processed;
                            else
                                safeError = "Beneficial-owner verification reconciliation is pending.";
                            break;
                        case SignaWebhookRecipientKind.Ambiguous:
                            safeError = "Signa session ownership requires restricted review.";
                            break;
                        case SignaWebhookRecipientKind.CorrelationMismatch:
                            safeError = "Signa receipt correlation requires restricted review.";
                            break;
                        default:
                            // Notification may precede the individual create
                            // response or an operator's beneficial-owner bind.
                            // It remains retained without reference-only binding.
                            safeError = "Signa receipt is awaiting a matching verification attempt.";
                            break;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _db.ChangeTracker.Clear();
                await FinishAsync(claim, WebhookProcessingStatus.Pending,
                    "Signa receipt processing will be retried.", CancellationToken.None);
                throw;
            }
            catch (Exception)
            {
                // Never persist a provider exception message: it can contain
                // applicant data or a hosted bearer link.
                _db.ChangeTracker.Clear();
                safeError = "Signa receipt processing will be retried.";
            }

            _db.ChangeTracker.Clear();
            if (await FinishAsync(claim, outcome, safeError, ct) &&
                outcome is WebhookProcessingStatus.Processed or WebhookProcessingStatus.Ignored)
                finished++;
        }

        return finished;
    }

    public static SignaWebhookRecipient ResolveRecipient(
        SignaWebhookNotification notification,
        IReadOnlyCollection<SignaWebhookBindingCandidate> candidates)
    {
        if (candidates.Count == 0)
            return new(SignaWebhookRecipientKind.Unknown, null);
        // Include archived/deleted bindings. Hiding old evidence never releases
        // the provider session for another person or another subject type.
        if (candidates.Count != 1)
            return new(SignaWebhookRecipientKind.Ambiguous, null);
        var candidate = candidates.Single();
        if (candidate.Kind is not (SignaWebhookRecipientKind.Individual or SignaWebhookRecipientKind.BusinessOwner) ||
            !string.Equals(candidate.ProviderBusinessId, notification.BusinessId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(candidate.CustomerReference, notification.CustomerReference, StringComparison.Ordinal))
            return new(SignaWebhookRecipientKind.CorrelationMismatch, null);
        return !candidate.IsCurrent || candidate.IsDeleted
            ? new(SignaWebhookRecipientKind.Stale, candidate.AttemptId)
            : new(candidate.Kind, candidate.AttemptId);
    }

    public static SignaWebhookNotification ParseNotification(byte[] rawPayload)
    {
        if (rawPayload is null || rawPayload.Length is 0 or > MaximumPayloadBytes)
            throw InvalidPayload();
        try
        {
            // Reject replacement-character decoding so persisted text can be
            // faithfully round-tripped to the authenticated raw UTF-8 bytes.
            _ = StrictUtf8.GetCharCount(rawPayload);
            using var document = JsonDocument.Parse(rawPayload, new JsonDocumentOptions { MaxDepth = 32 });
            var root = document.RootElement;
            EnsureUniqueObject(root);
            var eventType = RequiredText(root, "event");
            if (eventType is not ("merchant.kyc.session.completed" or "merchant.kyc.session.expired"))
                throw InvalidPayload();
            if (!root.TryGetProperty("data", out var data))
                throw InvalidPayload();
            EnsureUniqueObject(data);
            var sessionId = CanonicalUuid(RequiredText(data, "session_id"));
            var businessId = CanonicalUuid(RequiredText(data, "business_id"));
            var customerReference = RequiredText(data, "customer_reference");
            if (customerReference.Length > 100 || customerReference != customerReference.Trim() ||
                customerReference.Any(char.IsControl))
                throw InvalidPayload();
            if (eventType == "merchant.kyc.session.completed" &&
                RequiredText(data, "result") is not ("APPROVED" or "REJECTED"))
                throw InvalidPayload();

            return new SignaWebhookNotification(eventType, sessionId, businessId, customerReference);
        }
        catch (JsonException)
        {
            throw InvalidPayload();
        }
        catch (DecoderFallbackException)
        {
            throw InvalidPayload();
        }
    }

    public static string CreateEventId(string connectionFingerprint, SignaWebhookNotification notification)
    {
        if (connectionFingerprint is null || connectionFingerprint.Length != 64 ||
            connectionFingerprint.Any(x => !Uri.IsHexDigit(x)))
            throw new InvalidOperationException("Signa connection configuration is invalid.");
        var value = string.Join("|", "signa", connectionFingerprint.ToLowerInvariant(),
            notification.BusinessId, notification.SessionId, notification.EventType);
        return EventKeyPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    private async Task<WebhookEvent?> FindReceiptAsync(string eventId, CancellationToken ct) =>
        await _db.WebhookEvents.IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(x => x.ProviderCode == ProviderCode.Blaaiz && x.ProviderEventId == eventId, ct);

    private static BlaaizWebhookResult DuplicateResult(WebhookEvent receipt, SignaWebhookNotification notification)
    {
        var stored = ParseNotification(StrictUtf8.GetBytes(receipt.RawPayloadJson));
        if (stored != notification)
            throw new ArgumentException("Signa webhook conflicts with an existing receipt.");
        // Soft-deleted history still owns this key and must not be reactivated.
        return Result(receipt, true);
    }

    private static BlaaizWebhookResult Result(WebhookEvent receipt, bool duplicate) =>
        new(receipt.Id, receipt.EventType, receipt.ProcessingStatus.ToString(), duplicate);

    private void EnsureEnabled()
    {
        if (!_signa.IsEnabled || !_blaaiz.IsEnabled)
            throw new InvalidOperationException("Signa verification is disabled.");
    }

    private string CaptureFingerprint(string expectedBusinessId)
    {
        var configured = CanonicalUuid(_signa.ProviderBusinessId);
        var connection = _client.CaptureConnection();
        var fingerprint = _client.GetConnectionFingerprint();
        if (configured != expectedBusinessId || configured != CanonicalUuid(connection.ProviderBusinessId) ||
            !string.Equals(fingerprint, connection.Fingerprint, StringComparison.Ordinal) ||
            fingerprint.Length != 64 || fingerprint.Any(x => !Uri.IsHexDigit(x)))
            throw new InvalidOperationException("Signa connection configuration is invalid.");
        return fingerprint;
    }

    private async Task<ReceiptClaim?> ClaimAsync(Guid receiptId, CancellationToken ct)
    {
        var startedAt = DateTime.UtcNow;
        var retryBefore = startedAt.AddSeconds(-30);
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var changed = await _db.WebhookEvents.Where(x => x.Id == receiptId && !x.IsDeleted &&
                x.ProcessingStatus == WebhookProcessingStatus.Pending &&
                !_db.WebhookProcessingAttempts.Any(a => a.WebhookEventId == x.Id && a.StartedAt > retryBefore))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.ProcessingStatus, WebhookProcessingStatus.Processing)
                .SetProperty(x => x.LastUpdatedAt, startedAt)
                .SetProperty(x => x.ErrorMessage, (string?)null), ct);
        if (changed != 1)
            return null;
        var attempt = new WebhookProcessingAttempt
        {
            WebhookEventId = receiptId,
            Status = WebhookProcessingStatus.Processing,
            StartedAt = startedAt
        };
        _db.WebhookProcessingAttempts.Add(attempt);
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        _db.Entry(attempt).State = EntityState.Detached;
        return new ReceiptClaim(receiptId, attempt.Id, startedAt);
    }

    private async Task<bool> FinishAsync(ReceiptClaim claim, WebhookProcessingStatus outcome,
        string? safeError, CancellationToken ct)
    {
        var finishedAt = DateTime.UtcNow;
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var changed = await _db.WebhookEvents.Where(x => x.Id == claim.ReceiptId && !x.IsDeleted &&
                x.ProcessingStatus == WebhookProcessingStatus.Processing && x.LastUpdatedAt == claim.StartedAt)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.ProcessingStatus, outcome)
                .SetProperty(x => x.LastUpdatedAt, finishedAt)
                .SetProperty(x => x.ProcessedAt, outcome == WebhookProcessingStatus.Pending ? (DateTime?)null : finishedAt)
                .SetProperty(x => x.ErrorMessage, safeError), ct);
        await _db.WebhookProcessingAttempts.Where(x => x.Id == claim.AttemptId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, changed == 1 ? outcome : WebhookProcessingStatus.Failed)
                .SetProperty(x => x.FinishedAt, finishedAt)
                .SetProperty(x => x.ErrorMessage, changed == 1 ? safeError : "Signa receipt claim changed; reconciliation will continue."), ct);
        await tx.CommitAsync(ct);
        return changed == 1;
    }

    private static bool HasLiveLease(SignaVerificationAttempt attempt) =>
        attempt.OperationLeaseOwner.HasValue && attempt.OperationLeaseUntilUtc > DateTime.UtcNow;

    private static bool HasSettledOutcome(SignaVerificationAttempt attempt) =>
        attempt.SessionStatus is SignaVerificationSessionStatus.Rejected or
            SignaVerificationSessionStatus.Expired or SignaVerificationSessionStatus.Cancelled ||
        attempt.SessionStatus == SignaVerificationSessionStatus.Approved &&
        attempt.AssociationStatus is SignaCustomerAssociationStatus.Linked or SignaCustomerAssociationStatus.AlreadyVerified;

    private static void EnsureUniqueObject(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw InvalidPayload();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!names.Add(property.Name))
                throw InvalidPayload();
        }
    }

    private static string RequiredText(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(value.GetString()))
            throw InvalidPayload();
        return value.GetString()!;
    }

    private static string CanonicalUuid(string? value) =>
        value is { Length: 36 } && Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty
            ? id.ToString("D") : throw InvalidPayload();

    private static ArgumentException InvalidPayload() => new("Invalid Signa webhook payload.");

    private sealed record ReceiptClaim(Guid ReceiptId, Guid AttemptId, DateTime StartedAt);
}

// Correlation facts only; no verdict, AML categories, applicant PII or launch URL.
public sealed record SignaWebhookNotification(string EventType, string SessionId, string BusinessId, string CustomerReference)
{
    public override string ToString() => "Signa webhook notification";
}

// Candidates have already been selected by exact provider/connection/session
// identity. These correlation facts never substitute for that database lookup.
public sealed record SignaWebhookBindingCandidate(
    Guid AttemptId, SignaWebhookRecipientKind Kind, string? ProviderBusinessId,
    string CustomerReference, bool IsCurrent, bool IsDeleted)
{
    public override string ToString() => "Restricted Signa session binding";
}

public sealed record SignaWebhookRecipient(SignaWebhookRecipientKind Kind, Guid? AttemptId);

public enum SignaWebhookRecipientKind
{
    Unknown = 0,
    Individual = 1,
    BusinessOwner = 2,
    Ambiguous = 3,
    CorrelationMismatch = 4,
    Stale = 5
}
