using System.Net;
using System.Text;
using System.Text.Json;
using KorridorX.Dtos.Wallets;
using KorridorX.Exceptions;
using KorridorX.Models.Enums;
using KorridorX.Providers.Remittance.Blaaiz;
using KorridorX.Providers.Remittance.Blaaiz.Models;
using KorridorX.Services.Providers;
using Xunit;

namespace KorridorX.Tests;

public sealed class BlaaizConsumerIdentificationContractTests
{
    [Theory]
    [InlineData("{}", BlaaizTinPresence.Unknown)]
    [InlineData("{\"tin\":null}", BlaaizTinPresence.Missing)]
    [InlineData("{\"tin\":\"11122233344\"}", BlaaizTinPresence.Present)]
    [InlineData("{\"tin\":\"\"}", BlaaizTinPresence.Unknown)]
    [InlineData("{\"tin\":\"  \"}", BlaaizTinPresence.Unknown)]
    [InlineData("{\"tin\":12345678901}", BlaaizTinPresence.Unknown)]
    [InlineData("{\"tin\":true}", BlaaizTinPresence.Unknown)]
    [InlineData("{\"tin\":[]}", BlaaizTinPresence.Unknown)]
    [InlineData("{\"tin\":{\"value\":\"11122233344\"}}", BlaaizTinPresence.Unknown)]
    [InlineData("{\"tin\":null,\"tin\":\"11122233344\"}", BlaaizTinPresence.Unknown)]
    [InlineData("{\"tin\":\"11122233344\",\"tin\":null}", BlaaizTinPresence.Unknown)]
    public void Raw_provider_field_retains_only_safe_presence(string json, BlaaizTinPresence expected)
    {
        var result = JsonSerializer.Deserialize<BlaaizCustomerData>(json)!;
        Assert.Equal(expected, result.TinPresence);
        Assert.DoesNotContain("11122233344", JsonSerializer.Serialize(result));
    }

    [Theory]
    [InlineData(BlaaizTinPresence.Unknown)]
    [InlineData(BlaaizTinPresence.Missing)]
    [InlineData(BlaaizTinPresence.Present)]
    public void Diagnostic_serialization_cannot_become_a_confirmed_provider_value(BlaaizTinPresence presence)
    {
        var json = JsonSerializer.Serialize(new BlaaizCustomerData { TinPresence = presence });
        Assert.Equal(BlaaizTinPresence.Unknown, JsonSerializer.Deserialize<BlaaizCustomerData>(json)!.TinPresence);
    }

    [Theory]
    [InlineData(",\"tin\":null", BlaaizTinPresence.Missing)]
    [InlineData(",\"tin\":\"11122233344\"", BlaaizTinPresence.Present)]
    [InlineData("", BlaaizTinPresence.Unknown)]
    public async Task Live_GET_parses_presence_before_audit_redaction_and_does_not_retain_identifier(string field, BlaaizTinPresence expected)
    {
        var response = "{\"data\":{\"id\":\"individual-1\",\"type\":\"individual\",\"verification_status\":\"VERIFIED\",\"country\":\"NG\"" + field + "}}";
        using var handler = new Handler(response);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://blaaiz.example.test") };
        var audit = new Audit();
        var result = await new BlaaizApiClient(http, new Token(), audit).GetCustomerAsync("individual-1", Guid.NewGuid());
        Assert.Equal(HttpMethod.Get, handler.Method);
        Assert.Equal("/api/external/customer/individual-1", handler.Path);
        Assert.Equal(expected, result.Data.Data.TinPresence);
        Assert.Equal("NG", result.Data.Data.Country);
        Assert.DoesNotContain("11122233344", JsonSerializer.Serialize(result));
        Assert.DoesNotContain("11122233344", audit.Response ?? "");
        Assert.Equal(result.RawResponseJson, audit.Response);
        using var safe = JsonDocument.Parse(result.RawResponseJson);
        Assert.True(safe.RootElement.GetProperty("details_omitted").GetBoolean());
        Assert.False(safe.RootElement.GetProperty("data").TryGetProperty("tin", out _));
        // The safe diagnostic projection cannot be used to infer presence.
        Assert.Equal(BlaaizTinPresence.Unknown, JsonSerializer.Deserialize<BlaaizCustomerEnvelope>(result.RawResponseJson)!.Data.TinPresence);
    }

    [Theory]
    [InlineData(false, "malformed")]
    [InlineData(true, "malformed")]
    [InlineData(false, "malformed-escaped")]
    [InlineData(true, "malformed-escaped")]
    [InlineData(false, "rejection")]
    [InlineData(true, "rejection")]
    [InlineData(false, "incompatible")]
    [InlineData(true, "incompatible")]
    public async Task Individual_GET_and_PUT_fail_closed_for_sensitive_or_malformed_provider_diagnostics(bool update, string shape)
    {
        const string value = "11122233344";
        var escaped = string.Concat(value.Select(c => "\\u" + ((int)c).ToString("x4")));
        var response = shape switch
        {
            "malformed" => "{\"data\":{\"tin\":\"" + value + "\",",
            "malformed-escaped" => "{\"message\":\"" + escaped + "\",",
            "rejection" => "{\"message\":\"invalid " + escaped + "\",\"code\":\"" + value + "\",\"request_id\":\"" + value + "\",\"errors\":{\"tin\":[\"" + value + "\"]}}",
            _ => "{\"data\":{\"country\":{\"echo\":\"" + value + "\"},\"tin\":\"" + value + "\"}}"
        };
        using var handler = new Handler(response, shape == "rejection" ? HttpStatusCode.BadRequest : HttpStatusCode.OK);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://blaaiz.example.test") };
        var audit = new Audit(); var api = new BlaaizApiClient(http, new Token(), audit);
        var error = await Assert.ThrowsAsync<ProviderIntegrationException>(() => update
            ? api.UpdateIndividualCustomerTinAsync("individual-1", value, Guid.NewGuid())
            : api.GetCustomerAsync("individual-1", Guid.NewGuid()));
        foreach (var captured in new[] { audit.Request, audit.Response, audit.Error, error.Message, error.ProviderResponse, error.ToString() })
        {
            Assert.DoesNotContain(value, captured ?? "");
            Assert.DoesNotContain(escaped, captured ?? "");
        }
        Assert.Null(error.InnerException); Assert.Null(error.ValidationErrors);
        Assert.Null(error.ProviderErrorCode); Assert.Null(error.ProviderRequestReference);
        Assert.Contains("details_omitted", audit.Response!);
    }

    [Fact]
    public void Additive_receiving_status_contract_keeps_old_status_and_only_exposes_label_and_country()
    {
        var dto = new ConsumerWalletReceivingAccountDto("ActionRequired", "Identification required", Guid.NewGuid(), null, false,
            new("Bank Verification Number (BVN)", "NG"));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(dto, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Equal("ActionRequired", json.RootElement.GetProperty("status").GetString());
        Assert.False(json.RootElement.GetProperty("canRetry").GetBoolean());
        Assert.Equal(new[] { "countryCode", "label" }, json.RootElement.GetProperty("identification").EnumerateObject().Select(x => x.Name).Order());
        Assert.Null(new ConsumerWalletReceivingAccountDto("Pending", "Wait", null, null, false).Identification);
    }

    private sealed class Token : IBlaaizTokenService
    {
        public Task<string> GetAccessTokenAsync(CancellationToken ct = default) => Task.FromResult("unit-test-token");
    }
    private sealed class Handler(string response, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public string? Path { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Method = request.Method; Path = request.RequestUri?.PathAndQuery;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(response, Encoding.UTF8, "application/json") });
        }
    }
    private sealed class Audit : IProviderRequestAuditService
    {
        public string? Response { get; private set; }
        public string? Request { get; private set; }
        public string? Error { get; private set; }
        public Task<Guid> StartAsync(ProviderCode providerCode, string endpoint, string httpMethod, string? requestHeadersJson,
            string? requestBodyJson, Guid? relatedTransferId = null, Guid? relatedCollectionId = null, Guid? relatedPayoutId = null,
            CancellationToken ct = default) { Request = requestBodyJson; return Task.FromResult(Guid.NewGuid()); }
        public Task CompleteAsync(Guid requestLogId, int responseStatusCode, string? responseBodyJson, long durationMs, CancellationToken ct = default)
        { Response = responseBodyJson; return Task.CompletedTask; }
        public Task FailAsync(Guid requestLogId, int? responseStatusCode, string? responseBodyJson, string errorMessage, long durationMs,
            CancellationToken ct = default) { Response = responseBodyJson; Error = errorMessage; return Task.CompletedTask; }
    }
}
