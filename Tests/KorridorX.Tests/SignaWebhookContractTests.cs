using System.Text;
using System.Text.Json;
using KorridorX.Controllers;
using KorridorX.Services.Webhooks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace KorridorX.Tests;

public sealed class SignaWebhookContractTests
{
    private const string SessionId = "55b6469b-f268-4b0a-98ba-dfe24170961f";
    private const string BusinessId = "4ca310fc-074a-4306-b29e-0d34ea5dfcce";
    private const string Reference = "kx-person-123";
    private static readonly string Fingerprint = new('a', 64);

    [Theory]
    [InlineData("merchant.kyc.session.completed")]
    [InlineData("merchant.kyc.session.expired")]
    public void AcceptsDocumentedNotificationAndPreservesExactReference(string eventType)
    {
        var parsed = SignaWebhookService.ParseNotification(Payload(eventType));
        Assert.Equal(eventType, parsed.EventType);
        Assert.Equal(SessionId, parsed.SessionId);
        Assert.Equal(BusinessId, parsed.BusinessId);
        Assert.Equal(Reference, parsed.CustomerReference);
        Assert.DoesNotContain(Reference, parsed.ToString());
    }

    [Theory]
    [InlineData("customer.status_changed")]
    [InlineData("collection.completed")]
    [InlineData("signa_id.grant.revoked")]
    [InlineData("merchant.kyc.session.cancelled")]
    [InlineData("MERCHANT.KYC.SESSION.COMPLETED")]
    public void RejectsUnrelatedOrUnsupportedEvents(string eventType)
    {
        Assert.Throws<ArgumentException>(() => SignaWebhookService.ParseNotification(Payload(eventType)));
    }

    [Theory]
    [InlineData("session_id")]
    [InlineData("business_id")]
    [InlineData("customer_reference")]
    [InlineData("result")]
    public void RejectsMissingCompletedCorrelationFields(string missing)
    {
        var fields = Fields();
        fields.Remove(missing);
        var raw = JsonSerializer.SerializeToUtf8Bytes(new { @event = "merchant.kyc.session.completed", data = fields });
        Assert.Throws<ArgumentException>(() => SignaWebhookService.ParseNotification(raw));
    }

    [Theory]
    [InlineData("session_id", "")]
    [InlineData("session_id", "arbitrary-session")]
    [InlineData("session_id", "00000000-0000-0000-0000-000000000000")]
    [InlineData("session_id", " 55b6469b-f268-4b0a-98ba-dfe24170961f ")]
    [InlineData("business_id", "business-123")]
    [InlineData("business_id", "00000000-0000-0000-0000-000000000000")]
    [InlineData("customer_reference", " ")]
    [InlineData("customer_reference", " kx-person-123")]
    [InlineData("customer_reference", "kx-person-123\n")]
    [InlineData("result", "PENDING")]
    public void RejectsMalformedCorrelationAndCompletedResult(string key, string value)
    {
        var fields = Fields();
        fields[key] = value;
        var raw = JsonSerializer.SerializeToUtf8Bytes(new { @event = "merchant.kyc.session.completed", data = fields });
        Assert.Throws<ArgumentException>(() => SignaWebhookService.ParseNotification(raw));
    }

    [Fact]
    public void RejectsOverlongReferenceWithoutEchoingIt()
    {
        var fields = Fields();
        fields["customer_reference"] = new string('z', 101);
        var raw = JsonSerializer.SerializeToUtf8Bytes(new { @event = "merchant.kyc.session.completed", data = fields });
        var error = Assert.Throws<ArgumentException>(() => SignaWebhookService.ParseNotification(raw));
        Assert.DoesNotContain(new string('z', 101), error.Message);
    }

    [Fact]
    public void RejectsDuplicatePropertiesAndInvalidUtf8()
    {
        var rootDuplicate = Encoding.UTF8.GetBytes("{\"event\":\"merchant.kyc.session.completed\",\"event\":\"merchant.kyc.session.expired\",\"data\":{}}");
        var dataDuplicate = Encoding.UTF8.GetBytes($"{{\"event\":\"merchant.kyc.session.completed\",\"data\":{{\"session_id\":\"{SessionId}\",\"session_id\":\"{SessionId}\",\"business_id\":\"{BusinessId}\",\"customer_reference\":\"{Reference}\",\"result\":\"APPROVED\"}}}}");
        Assert.Throws<ArgumentException>(() => SignaWebhookService.ParseNotification(rootDuplicate));
        Assert.Throws<ArgumentException>(() => SignaWebhookService.ParseNotification(dataDuplicate));
        Assert.Throws<ArgumentException>(() => SignaWebhookService.ParseNotification(new byte[] { 0xff, 0xfe, 0xfd }));
    }

    [Fact]
    public void NormalizesUuidCaseAndHashesConnectionBusinessSessionAndEvent()
    {
        var notification = SignaWebhookService.ParseNotification(Payload("merchant.kyc.session.completed"));
        var uppercase = Fields();
        uppercase["session_id"] = SessionId.ToUpperInvariant();
        uppercase["business_id"] = BusinessId.ToUpperInvariant();
        var parsedUppercase = SignaWebhookService.ParseNotification(JsonSerializer.SerializeToUtf8Bytes(
            new { @event = "merchant.kyc.session.completed", data = uppercase }));
        var key = SignaWebhookService.CreateEventId(Fingerprint, notification);

        Assert.Equal(key, SignaWebhookService.CreateEventId(Fingerprint.ToUpperInvariant(), parsedUppercase));
        Assert.NotEqual(key, SignaWebhookService.CreateEventId(new string('b', 64), notification));
        Assert.NotEqual(key, SignaWebhookService.CreateEventId(Fingerprint, notification with { BusinessId = Guid.NewGuid().ToString("D") }));
        Assert.NotEqual(key, SignaWebhookService.CreateEventId(Fingerprint, notification with { SessionId = Guid.NewGuid().ToString("D") }));
        Assert.NotEqual(key, SignaWebhookService.CreateEventId(Fingerprint, notification with { EventType = "merchant.kyc.session.expired" }));
        Assert.Equal(70, key.Length);
        Assert.StartsWith("signa:", key);
        Assert.DoesNotContain(Reference, key);
        Assert.DoesNotContain(SessionId, key);
        Assert.DoesNotContain(BusinessId, key);
        Assert.Null(typeof(SignaWebhookNotification).GetProperty("Result"));
    }

    [Fact]
    public async Task ControllerPassesExactRawUtf8AndReturnsOnlyDurableReceiptResult()
    {
        var service = new RecordingService();
        var raw = Encoding.UTF8.GetBytes("{\n  \"name\":\"Ilé ẹ̀kọ́\"\n}\r\n");
        var controller = Controller(service, raw);

        var result = await controller.Receive(CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(raw, service.ReceivedBody);
        Assert.Equal(1, service.EnqueueCalls);
    }

    [Fact]
    public async Task ControllerRejectsChunkedOversizeBodyBeforeEnqueue()
    {
        var service = new RecordingService();
        var controller = Controller(service, new byte[SignaWebhookService.MaximumPayloadBytes + 1]);
        controller.Request.ContentLength = null;

        var result = Assert.IsType<StatusCodeResult>(await controller.Receive(CancellationToken.None));

        Assert.Equal(StatusCodes.Status413PayloadTooLarge, result.StatusCode);
        Assert.Equal(0, service.EnqueueCalls);
    }

    [Fact]
    public async Task ControllerRejectsMultipleHeaderValuesBeforeEnqueue()
    {
        var service = new RecordingService();
        var controller = Controller(service, Payload("merchant.kyc.session.completed"));
        controller.Request.Headers["x-blaaiz-signature"] = new StringValues(new[] { "first", "second" });

        Assert.IsType<UnauthorizedResult>(await controller.Receive(CancellationToken.None));
        Assert.Equal(0, service.EnqueueCalls);
    }

    private static byte[] Payload(string eventType) =>
        JsonSerializer.SerializeToUtf8Bytes(new { @event = eventType, data = Fields() });

    private static Dictionary<string, string> Fields() => new()
    {
        ["session_id"] = SessionId,
        ["business_id"] = BusinessId,
        ["customer_reference"] = Reference,
        ["result"] = "APPROVED"
    };

    private static BlaaizSignaWebhooksController Controller(RecordingService service, byte[] raw)
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(raw);
        context.Request.Headers["x-blaaiz-signature"] = new string('a', 64);
        context.Request.Headers["x-blaaiz-timestamp"] = "1795608000";
        return new BlaaizSignaWebhooksController(service)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
    }

    private sealed class RecordingService : ISignaWebhookService
    {
        public byte[]? ReceivedBody { get; private set; }
        public int EnqueueCalls { get; private set; }
        public Task<BlaaizWebhookResult> EnqueueAsync(byte[] rawPayload, string? signature, string? timestamp,
            CancellationToken ct = default)
        {
            ReceivedBody = rawPayload;
            EnqueueCalls++;
            return Task.FromResult(new BlaaizWebhookResult(Guid.NewGuid(), "merchant.kyc.session.completed", "Pending", false));
        }
        public Task<int> ProcessPendingAsync(int batchSize, CancellationToken ct = default) => Task.FromResult(0);
    }
}
