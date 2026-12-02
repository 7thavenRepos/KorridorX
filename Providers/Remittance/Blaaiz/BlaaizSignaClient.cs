using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using KorridorX.Configuration;
using KorridorX.Models.Enums;
using KorridorX.Providers.Remittance.Blaaiz.Models;
using KorridorX.Services.Providers;
using Microsoft.Extensions.Options;

namespace KorridorX.Providers.Remittance.Blaaiz;

public sealed class BlaaizSignaClient : IBlaaizSignaClient
{
    private const string SessionsPath = "/api/external/compliance/kyc/sessions";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new SignaUtcDateTimeConverter() }
    };
    private static readonly HashSet<string> SessionStatuses = new(StringComparer.Ordinal)
        { "CREATED", "AWAITING_INPUT", "IN_REVIEW", "APPROVED", "REJECTED", "EXPIRED", "CANCELLED" };
    private static readonly HashSet<string> RequirementNames = new(StringComparer.Ordinal)
        { "DOCUMENTS", "SELFIE", "FACE_MATCH", "PROOF_OF_ADDRESS", "AML_SCREENING" };
    private readonly IHttpClientFactory _clients;
    private readonly IBlaaizTokenService _tokens;
    private readonly IProviderRequestAuditService _audit;
    private readonly BlaaizOptions _provider;
    private readonly SignaOptions _signa;

    public BlaaizSignaClient(IHttpClientFactory clients, IBlaaizTokenService tokens,
        IProviderRequestAuditService audit, IOptions<BlaaizOptions> provider, IOptions<SignaOptions> signa)
    {
        _clients = clients;
        _tokens = tokens;
        _audit = audit;
        _provider = provider.Value;
        _signa = signa.Value;
    }

    public BlaaizSignaConnection CaptureConnection()
    {
        if (!_provider.IsEnabled || !_signa.IsEnabled)
            throw new InvalidOperationException("Signa verification is not enabled.");
        if (!Uri.TryCreate((_provider.BaseUrl ?? "").TrimEnd('/') + "/", UriKind.Absolute, out var api) ||
            !IsTrustedHttps(api) || !string.IsNullOrEmpty(api.Query) ||
            string.IsNullOrWhiteSpace(_provider.TokenEndpoint) ||
            !Uri.TryCreate(api, _provider.TokenEndpoint, out var token) || !IsTrustedHttps(token) ||
            !string.Equals(api.Authority, token.Authority, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(token.Query) || string.IsNullOrWhiteSpace(_provider.ClientId) ||
            string.IsNullOrWhiteSpace(_provider.ClientSecret) || !IsUuid(_signa.ProviderBusinessId))
            throw new InvalidOperationException("Signa requires the configured HTTPS provider connection, credentials and business identity.");
        if (_signa.RedirectUrl is not null &&
            (!Uri.TryCreate(_signa.RedirectUrl, UriKind.Absolute, out var redirect) || !IsTrustedHttps(redirect) || _signa.RedirectUrl.Length > 2048))
            throw new InvalidOperationException("The configured Signa return URL must be an HTTPS URL.");
        var businessId = Guid.Parse(_signa.ProviderBusinessId).ToString("D");
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new[] { api.AbsoluteUri, token.AbsoluteUri, _provider.ClientId, businessId }))));
        return new BlaaizSignaConnection
        {
            ApiBaseUri = api, TokenUri = token, ClientId = _provider.ClientId,
            ProviderBusinessId = businessId, Fingerprint = fingerprint
        };
    }

    public string GetConnectionFingerprint() => CaptureConnection().Fingerprint;

    public async Task<BlaaizSignaSession> CreateSessionAsync(string storedExactRequestJson, CancellationToken ct = default)
    {
        var connection = CaptureConnection();
        var create = ReadCreateRequest(storedExactRequestJson);
        var result = await SendAsync<BlaaizSignaSession>(connection, HttpMethod.Post, SessionsPath,
            storedExactRequestJson, "create-session", _tokens.GetSignaCreateAccessTokenAsync,
            value => IsValidSession(value, connection) &&
                string.Equals(value.CustomerReference, create.CustomerReference, StringComparison.Ordinal) &&
                string.Equals(value.FulfilmentMode, create.FulfilmentMode, StringComparison.Ordinal) &&
                value.Requirements.ToHashSet(StringComparer.Ordinal).SetEquals(create.Requirements), ct);
        result.Value.RequestLogId = result.LogId;
        CanonicalizeSession(result.Value);
        return result.Value;
    }

    public async Task<BlaaizSignaSession> GetSessionAsync(string sessionId, CancellationToken ct = default)
    {
        var connection = CaptureConnection();
        var id = RequireUuid(sessionId);
        var result = await SendAsync<BlaaizSignaSession>(connection, HttpMethod.Get, SessionsPath + "/" + id,
            null, "read-session", _tokens.GetSignaReadAccessTokenAsync,
            value => IsValidSession(value, connection) && SameUuid(value.Id, id), ct);
        result.Value.RequestLogId = result.LogId;
        CanonicalizeSession(result.Value);
        return result.Value;
    }

    public async Task<BlaaizSignaLink> IssueVerificationLinkAsync(string sessionId, CancellationToken ct = default)
    {
        var connection = CaptureConnection();
        var id = RequireUuid(sessionId);
        var result = await SendAsync<BlaaizSignaLink>(connection, HttpMethod.Post, SessionsPath + "/" + id + "/verification-link",
            null, "issue-link", _tokens.GetSignaCreateAccessTokenAsync,
            value => IsValidLink(value.VerificationLink) && value.LinkExpiresAt is not null, ct);
        result.Value.RequestLogId = result.LogId;
        return result.Value;
    }

    public async Task<BlaaizSignaSession> CancelSessionAsync(string sessionId, CancellationToken ct = default)
    {
        var connection = CaptureConnection();
        var id = RequireUuid(sessionId);
        await SendAsync<JsonElement>(connection, HttpMethod.Post, SessionsPath + "/" + id + "/cancel", null,
            "cancel-session", _tokens.GetSignaCancelAccessTokenAsync, _ => true, ct, allowMessageOnly: true);
        try { return await GetSessionAsync(id, ct); }
        catch { throw new BlaaizSignaException("Signa cancellation succeeded but its resulting state requires reconciliation.", true); }
    }

    public async Task<BlaaizSignaApplicantData> GetApplicantDataAsync(string sessionId, CancellationToken ct = default)
    {
        var connection = CaptureConnection();
        var id = RequireUuid(sessionId);
        var result = await SendAsync<BlaaizSignaApplicantData>(connection, HttpMethod.Get, SessionsPath + "/" + id + "/applicant-data",
            null, "read-applicant", _tokens.GetSignaPiiReadAccessTokenAsync,
            value => SameUuid(value.SessionId, id), ct);
        result.Value.RequestLogId = result.LogId;
        result.Value.SessionId = Guid.Parse(result.Value.SessionId).ToString("D");
        return result.Value;
    }

    public async Task<BlaaizSignaCustomer> AssociateCustomerAsync(string customerId, string sessionId, CancellationToken ct = default)
    {
        var connection = CaptureConnection();
        if (!_signa.AllowCustomerAssociation)
            throw new InvalidOperationException("Signa payment-customer association is not enabled.");
        var id = RequireUuid(customerId);
        var session = RequireUuid(sessionId);
        var body = JsonSerializer.Serialize(new { signa_session_id = session });
        var result = await SendAsync<BlaaizSignaCustomer>(connection, HttpMethod.Post,
            "/api/external/customer/" + id + "/kyc-session", body, "associate-customer",
            _tokens.GetSignaCustomerAssociationAccessTokenAsync,
            value => IsValidCustomer(value, connection, id) && string.Equals(value.VerificationStatus, "VERIFIED", StringComparison.Ordinal), ct);
        result.Value.RequestLogId = result.LogId;
        CanonicalizeCustomer(result.Value);
        return result.Value;
    }

    public async Task<BlaaizSignaCustomer> GetCustomerAsync(string customerId, CancellationToken ct = default)
    {
        var connection = CaptureConnection();
        var id = RequireUuid(customerId);
        var result = await SendAsync<BlaaizSignaCustomer>(connection, HttpMethod.Get, "/api/external/customer/" + id,
            null, "read-customer", _tokens.GetSignaCustomerReadAccessTokenAsync,
            value => IsValidCustomer(value, connection, id), ct);
        result.Value.RequestLogId = result.LogId;
        CanonicalizeCustomer(result.Value);
        return result.Value;
    }

    private static BlaaizSignaCreateRequest ReadCreateRequest(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 16384)
            throw new InvalidOperationException("A persisted Signa create request is required.");
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            var names = new HashSet<string>(StringComparer.Ordinal);
            var allowed = new HashSet<string>(StringComparer.Ordinal)
                { "customer_reference", "idempotency_key", "requirements", "fulfilment_mode", "redirect_url" };
            foreach (var property in document.RootElement.EnumerateObject())
                if (!allowed.Contains(property.Name) || !names.Add(property.Name)) throw new JsonException();
            var value = JsonSerializer.Deserialize<BlaaizSignaCreateRequest>(json, JsonOptions) ?? throw new JsonException();
            if (!SafeReference(value.CustomerReference) || !SafeReference(value.IdempotencyKey) ||
                value.FulfilmentMode != "HOSTED" || value.Requirements is null ||
                value.Requirements.Length < 4 || value.Requirements.Length > 5 ||
                value.Requirements.Distinct(StringComparer.Ordinal).Count() != value.Requirements.Length ||
                value.Requirements.Any(x => !RequirementNames.Contains(x)) ||
                !new[] { "DOCUMENTS", "SELFIE", "FACE_MATCH", "AML_SCREENING" }.All(value.Requirements.Contains) ||
                (value.RedirectUrl is not null && (value.RedirectUrl.Length > 2048 ||
                    !Uri.TryCreate(value.RedirectUrl, UriKind.Absolute, out var redirect) || !IsTrustedHttps(redirect))))
                throw new JsonException();
            return value;
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The persisted Signa create request is not a supported complete identity-verification contract.");
        }
    }

    private async Task<(T Value, Guid LogId)> SendAsync<T>(BlaaizSignaConnection connection, HttpMethod method,
        string path, string? body, string operation, Func<CancellationToken, Task<string>> acquireToken,
        Func<T, bool> validate, CancellationToken ct, bool allowMessageOnly = false)
    {
        var token = await acquireToken(ct);
        // Rotation to another authority/client/business must not use an old attempt's token or endpoint.
        if (!string.Equals(CaptureConnection().Fingerprint, connection.Fingerprint, StringComparison.Ordinal))
            throw new InvalidOperationException("The Signa provider connection changed. Retry the operation after reconciliation.");
        var uri = new Uri(connection.ApiBaseUri, path);
        if (!IsTrustedHttps(uri) || !string.Equals(uri.Authority, connection.ApiBaseUri.Authority, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Signa requests must use the configured provider authority.");
        var logId = await _audit.StartAsync(ProviderCode.Blaaiz, uri.AbsolutePath, method.Method,
            JsonSerializer.Serialize(new { contentType = "application/json" }),
            JsonSerializer.Serialize(new { operation, request_body_present = body is not null }), ct: ct);
        var watch = Stopwatch.StartNew();
        var sent = false;
        int? statusCode = null;
        try
        {
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            var client = _clients.CreateClient("BlaaizSigna");
            sent = true;
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            statusCode = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                var unknown = method == HttpMethod.Post && (statusCode >= 500 || statusCode == 408);
                throw new BlaaizSignaException("Signa could not complete the requested verification operation.", unknown, statusCode, logId);
            }
            var raw = await ReadBoundedResponseAsync(response, ct);
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
            T value;
            if (!root.TryGetProperty("data", out var data) || data.ValueKind == JsonValueKind.Null)
            {
                if (!allowMessageOnly) throw new JsonException();
                value = default!;
            }
            else
            {
                value = data.Deserialize<T>(JsonOptions)!;
                if (value is null || !validate(value)) throw new JsonException();
            }
            await _audit.CompleteAsync(logId, statusCode.Value,
                JsonSerializer.Serialize(new { operation, outcome = "validated" }), watch.ElapsedMilliseconds, ct);
            return (value, logId);
        }
        catch (BlaaizSignaException ex)
        {
            await RecordFailureAsync(logId, statusCode, watch.ElapsedMilliseconds);
            throw new BlaaizSignaException(ex.Message, ex.OutcomeUnknown, ex.ProviderStatusCode, logId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && method != HttpMethod.Post)
        {
            await RecordFailureAsync(logId, statusCode, watch.ElapsedMilliseconds);
            throw;
        }
        catch
        {
            await RecordFailureAsync(logId, statusCode, watch.ElapsedMilliseconds);
            throw new BlaaizSignaException("The Signa operation did not return a valid, confirmed result.",
                method == HttpMethod.Post && sent, statusCode, logId);
        }
    }

    private async Task RecordFailureAsync(Guid logId, int? statusCode, long elapsed)
    {
        try
        {
            const string message = "Signa operation requires review or reconciliation.";
            await _audit.FailAsync(logId, statusCode, JsonSerializer.Serialize(new { outcome = "unconfirmed" }), message, elapsed, CancellationToken.None);
        }
        catch { /* Preserve the safe operation error if auditing is temporarily unavailable. */ }
    }

    private static async Task<string> ReadBoundedResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        const int maxBytes = 262144;
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int count;
        while ((count = await stream.ReadAsync(chunk.AsMemory(), ct)) > 0)
        {
            if (buffer.Length + count > maxBytes) throw new JsonException();
            buffer.Write(chunk, 0, count);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // Provider timestamps are instants. DOB and document calendar dates remain strings in their DTOs.
    private sealed class SignaUtcDateTimeConverter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String || !reader.TryGetDateTime(out var value) ||
                value.Kind == DateTimeKind.Unspecified)
                throw new JsonException("A timezone-qualified provider timestamp is required.");
            return value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();
        }

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
        {
            if (value.Kind == DateTimeKind.Unspecified)
                throw new JsonException("A timezone-qualified provider timestamp is required.");
            writer.WriteStringValue(value.ToUniversalTime());
        }
    }

    private static bool IsValidSession(BlaaizSignaSession value, BlaaizSignaConnection connection) =>
        IsUuid(value.Id) && SameUuid(value.BusinessId, connection.ProviderBusinessId) && SafeReference(value.CustomerReference) &&
        SessionStatuses.Contains(value.Status) && (value.FulfilmentMode is "HOSTED" or "HEADLESS") &&
        value.Requirements is not null && value.Requirements.Length is >= 1 and <= 5 &&
        value.Requirements.All(RequirementNames.Contains) &&
        value.Requirements.Distinct(StringComparer.Ordinal).Count() == value.Requirements.Length &&
        (value.VerificationLink is null || IsValidLink(value.VerificationLink));

    private static bool IsValidCustomer(BlaaizSignaCustomer value, BlaaizSignaConnection connection, string id) =>
        SameUuid(value.Id, id) && string.Equals(value.Type, "individual", StringComparison.Ordinal) &&
        !string.IsNullOrWhiteSpace(value.VerificationStatus) &&
        (value.BusinessId is null || SameUuid(value.BusinessId, connection.ProviderBusinessId));

    private static void CanonicalizeSession(BlaaizSignaSession value)
    {
        value.Id = Guid.Parse(value.Id).ToString("D");
        value.BusinessId = Guid.Parse(value.BusinessId).ToString("D");
    }

    private static void CanonicalizeCustomer(BlaaizSignaCustomer value)
    {
        value.Id = Guid.Parse(value.Id).ToString("D");
        if (value.BusinessId is not null) value.BusinessId = Guid.Parse(value.BusinessId).ToString("D");
    }

    private static bool SafeReference(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 100 && !value.Any(char.IsControl);
    private static bool IsValidLink(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && IsTrustedHttps(uri);
    private static bool IsTrustedHttps(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Fragment);
    private static bool IsUuid(string? value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty;
    private static bool SameUuid(string? left, string? right) => IsUuid(left) && IsUuid(right) && Guid.Parse(left!) == Guid.Parse(right!);
    private static string RequireUuid(string value) => IsUuid(value) ? Guid.Parse(value).ToString("D") : throw new InvalidOperationException("A stored provider UUID is required.");
}
