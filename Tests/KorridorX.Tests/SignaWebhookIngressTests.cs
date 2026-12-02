using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KorridorX.Configuration;
using KorridorX.Data;
using KorridorX.Dtos.Compliance;
using KorridorX.Models.Enums;
using KorridorX.Providers.Remittance.Blaaiz;
using KorridorX.Providers.Remittance.Blaaiz.Models;
using KorridorX.Services.Compliance;
using KorridorX.Services.Webhooks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace KorridorX.Tests;

// These tests validate the durable ingress boundary only. PostgreSQL unique-key
// races and worker ExecuteUpdate/transaction claims require a relational test.
public sealed class SignaWebhookIngressTests
{
    private const string BusinessId = "4ca310fc-074a-4306-b29e-0d34ea5dfcce";
    private const string SessionId = "55b6469b-f268-4b0a-98ba-dfe24170961f";
    private const string Secret = "test-only-signa-webhook-secret";

    [Fact]
    public async Task EnqueuePersistsPendingReceiptBeforeReturningWithoutReconciling()
    {
        using var db = Context();
        var kyc = new NoReconciliation();
        var service = Service(db, kyc);
        var raw = Payload("person-1");
        var timestamp = Timestamp();

        var result = await service.EnqueueAsync(raw, Sign(raw, timestamp), timestamp);

        db.ChangeTracker.Clear();
        var receipt = await db.WebhookEvents.SingleAsync();
        Assert.Equal(receipt.Id, result.WebhookEventId);
        Assert.Equal(WebhookProcessingStatus.Pending, receipt.ProcessingStatus);
        Assert.Equal(Encoding.UTF8.GetString(raw), receipt.RawPayloadJson);
        Assert.False(result.IsDuplicate);
        Assert.Equal(0, kyc.Calls);
        Assert.Empty(await db.WebhookProcessingAttempts.ToListAsync());
    }

    [Fact]
    public async Task RedeliveryFindsSoftDeletedReceiptAndDoesNotReactivateIt()
    {
        using var db = Context();
        var service = Service(db, new NoReconciliation());
        var raw = Payload("person-1");
        var timestamp = Timestamp();
        var first = await service.EnqueueAsync(raw, Sign(raw, timestamp), timestamp);
        var receipt = await db.WebhookEvents.SingleAsync();
        receipt.ProcessingStatus = WebhookProcessingStatus.Processed;
        receipt.IsDeleted = true;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var second = await service.EnqueueAsync(raw, Sign(raw, timestamp), timestamp);

        Assert.True(second.IsDuplicate);
        Assert.Equal(first.WebhookEventId, second.WebhookEventId);
        Assert.Equal(1, await db.WebhookEvents.IgnoreQueryFilters().CountAsync());
        Assert.True((await db.WebhookEvents.IgnoreQueryFilters().SingleAsync()).IsDeleted);
    }

    [Fact]
    public async Task ReusingSameSessionEventWithDifferentReferenceIsRejected()
    {
        using var db = Context();
        var service = Service(db, new NoReconciliation());
        var timestamp = Timestamp();
        var raw = Payload("person-1");
        await service.EnqueueAsync(raw, Sign(raw, timestamp), timestamp);
        var conflicting = Payload("person-2");

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.EnqueueAsync(conflicting, Sign(conflicting, timestamp), timestamp));

        Assert.DoesNotContain("person-2", error.Message);
        Assert.Equal(1, await db.WebhookEvents.CountAsync());
        Assert.Equal(Encoding.UTF8.GetString(raw), (await db.WebhookEvents.SingleAsync()).RawPayloadJson);
    }

    [Fact]
    public async Task InvalidSignatureCannotPersistOrTriggerReconciliation()
    {
        using var db = Context();
        var kyc = new NoReconciliation();
        var service = Service(db, kyc);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.EnqueueAsync(Payload("person-1"), new string('0', 64), Timestamp()));

        Assert.Empty(await db.WebhookEvents.ToListAsync());
        Assert.Equal(0, kyc.Calls);
    }

    private static AppDbContext Context() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase("signa-webhook-ingress-" + Guid.NewGuid().ToString("N")).Options);

    private static SignaWebhookService Service(AppDbContext db, ISignaKycService kyc) => new(db,
        Options.Create(new SignaOptions { IsEnabled = true, ProviderBusinessId = BusinessId }),
        Options.Create(new BlaaizOptions { IsEnabled = true, WebhookSigningSecret = Secret, WebhookTimestampToleranceMinutes = 5 }),
        new NoProviderRequests(), kyc);

    private static byte[] Payload(string reference) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        @event = "merchant.kyc.session.completed",
        data = new { session_id = SessionId, business_id = BusinessId, customer_reference = reference, result = "APPROVED" }
    });

    private static string Timestamp() => DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    private static string Sign(byte[] raw, string timestamp)
    {
        var prefix = Encoding.ASCII.GetBytes(timestamp + ".");
        var input = prefix.Concat(raw).ToArray();
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(Secret));
        return Convert.ToHexString(hmac.ComputeHash(input)).ToLowerInvariant();
    }

    private sealed class NoProviderRequests : IBlaaizSignaClient
    {
        public BlaaizSignaConnection CaptureConnection() => new()
        {
            ApiBaseUri = new Uri("https://api-dev.blaaiz.com/"),
            TokenUri = new Uri("https://api-dev.blaaiz.com/oauth/token"),
            ClientId = "test-only-client", ProviderBusinessId = BusinessId, Fingerprint = new string('A', 64)
        };
        public string GetConnectionFingerprint() => CaptureConnection().Fingerprint;
        public Task<BlaaizSignaSession> CreateSessionAsync(string json, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<BlaaizSignaSession> GetSessionAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<BlaaizSignaLink> IssueVerificationLinkAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<BlaaizSignaSession> CancelSessionAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<BlaaizSignaApplicantData> GetApplicantDataAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<BlaaizSignaCustomer> AssociateCustomerAsync(string customerId, string sessionId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<BlaaizSignaCustomer> GetCustomerAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class NoReconciliation : ISignaKycService
    {
        public int Calls { get; private set; }
        public Task ReconcileAttemptAsync(Guid attemptId, CancellationToken ct = default) { Calls++; throw new NotSupportedException(); }
        public Task<SignaKycStatusDto> StartOrResumeAsync(Guid userId, Guid applicationId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SignaKycStatusDto> GetStatusAsync(Guid userId, Guid applicationId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SignaKycStatusDto> RefreshAsync(Guid userId, Guid applicationId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SignaKycLaunchDto> LaunchAsync(Guid userId, Guid applicationId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SignaKycStatusDto> CancelAsync(Guid userId, Guid applicationId, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
