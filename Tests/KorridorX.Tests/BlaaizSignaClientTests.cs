using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KorridorX.Configuration;
using KorridorX.Exceptions;
using KorridorX.Models.Enums;
using KorridorX.Providers.Remittance.Blaaiz;
using KorridorX.Providers.Remittance.Blaaiz.Models;
using KorridorX.Services.Providers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Xunit;

namespace KorridorX.Tests;

public sealed class BlaaizSignaClientTests
{
    private const string BusinessId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    private const string SessionId = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
    private const string CustomerId = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
    private const string OtherId = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
    private const string CreateJson = """
        { "customer_reference":"person_1", "idempotency_key":"attempt_1", "requirements":["DOCUMENTS","SELFIE","FACE_MATCH","AML_SCREENING","PROOF_OF_ADDRESS"], "fulfilment_mode":"HOSTED" }
        """;

    [Fact]
    public async Task Disabled_feature_does_not_acquire_a_token_or_send_a_request()
    {
        var fixture = new Fixture();
        fixture.Options.IsEnabled = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Client.CreateSessionAsync(CreateJson));
        Assert.Empty(fixture.Tokens.Calls);
        Assert.Equal(0, fixture.Http.Calls);
    }

    [Theory]
    [InlineData("http://provider.example.test", "/oauth/token")]
    [InlineData("https://provider.example.test", "https://another.example.test/oauth/token")]
    [InlineData("https://user:password@provider.example.test", "/oauth/token")]
    public async Task Insecure_or_foreign_authority_connections_are_rejected_before_tokens(string baseUrl, string endpoint)
    {
        var fixture = new Fixture();
        fixture.Provider.BaseUrl = baseUrl;
        fixture.Provider.TokenEndpoint = endpoint;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Client.CreateSessionAsync(CreateJson));
        Assert.Empty(fixture.Tokens.Calls);
        Assert.Equal(0, fixture.Http.Calls);
    }

    [Fact]
    public async Task Payment_only_token_implementations_cannot_silently_use_a_general_token()
    {
        var fixture = new Fixture();
        var tokens = new PaymentOnlyTokens();
        var client = new BlaaizSignaClient(fixture.Factory, tokens, fixture.Audit,
            Options.Create(fixture.Provider), Options.Create(fixture.Options));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetSessionAsync(SessionId));
        Assert.False(tokens.GeneralTokenRequested);
        Assert.Equal(0, fixture.Http.Calls);
    }

    [Fact]
    public async Task Create_sends_exact_persisted_request_and_does_not_audit_launch_credentials()
    {
        var fixture = new Fixture();
        string? body = null;
        fixture.Http.Respond = async request =>
        {
            Assert.Equal("BlaaizSigna", fixture.Factory.LastName);
            Assert.Equal("/api/external/compliance/kyc/sessions", request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            body = await request.Content!.ReadAsStringAsync();
            return Json(SessionJson());
        };
        var session = await fixture.Client.CreateSessionAsync(CreateJson);
        Assert.Equal(CreateJson, body);
        Assert.Equal(SessionId, session.Id);
        Assert.Equal(new[] { "create" }, fixture.Tokens.Calls);
        Assert.DoesNotContain("private-launch", fixture.Audit.Joined);
        Assert.DoesNotContain("scoped-only-token", fixture.Audit.Joined);
        Assert.DoesNotContain("private-launch", session.ToString());
    }

    [Fact]
    public async Task Undocumented_applicant_and_missing_identity_checks_are_rejected_before_http()
    {
        var fixture = new Fixture();
        var withApplicant = CreateJson.TrimEnd().TrimEnd('}') + ",\"applicant\":{\"first_name\":\"private\"}}";
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Client.CreateSessionAsync(withApplicant));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Client.CreateSessionAsync(CreateJson.Replace(",\"FACE_MATCH\"", "")));
        var amlOnly = JsonSerializer.Serialize(new BlaaizSignaCreateRequest
        {
            CustomerReference = "person_1", IdempotencyKey = "attempt_1", Requirements = ["AML_SCREENING"]
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Client.CreateSessionAsync(amlOnly));
        Assert.Equal(0, fixture.Http.Calls);
    }

    [Fact]
    public async Task Unknown_create_recovery_preserves_frozen_contract_after_policy_changes()
    {
        var fixture = new Fixture();
        fixture.Options.RequireProofOfAddress = false;
        fixture.Options.RedirectUrl = "https://korridorx.example.test/verification/old-return";
        var frozen = CreateJson.Replace(",\"PROOF_OF_ADDRESS\"", "").TrimEnd().TrimEnd('}') +
            ", \"redirect_url\":\"https://korridorx.example.test/verification/old-return\" }";
        // An unknown POST must reuse this original idempotency payload even after configuration changes.
        fixture.Options.RequireProofOfAddress = true;
        fixture.Options.RedirectUrl = "https://korridorx.example.test/verification/new-return";
        fixture.Http.Respond = async request =>
        {
            Assert.Equal(frozen, await request.Content!.ReadAsStringAsync());
            return Json(SessionJson().Replace(",\"PROOF_OF_ADDRESS\"", ""));
        };
        var recovered = await fixture.Client.CreateSessionAsync(frozen);
        Assert.Equal(SessionId, recovered.Id);
        Assert.DoesNotContain("PROOF_OF_ADDRESS", recovered.Requirements);
        Assert.Equal(new[] { "create" }, fixture.Tokens.Calls);
    }

    [Theory]
    [InlineData("http://return.example.test/verification")]
    [InlineData("https://user:password@return.example.test/verification")]
    [InlineData("https://return.example.test/verification#fragment")]
    public async Task Frozen_redirects_still_require_a_safe_HTTPS_contract(string redirect)
    {
        var fixture = new Fixture();
        var frozen = CreateJson.TrimEnd().TrimEnd('}') + ",\"redirect_url\":" + JsonSerializer.Serialize(redirect) + "}";
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Client.CreateSessionAsync(frozen));
        Assert.Equal(0, fixture.Http.Calls);
        Assert.Empty(fixture.Tokens.Calls);
    }

    [Theory]
    [InlineData("../other-session")]
    [InlineData("https://elsewhere.example/session")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task Only_stored_nonempty_UUIDs_can_enter_provider_paths(string value)
    {
        var fixture = new Fixture();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Client.GetSessionAsync(value));
        Assert.Empty(fixture.Tokens.Calls);
        Assert.Equal(0, fixture.Http.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Wrong_session_or_business_cannot_be_correlated(bool wrongSession)
    {
        var fixture = new Fixture();
        fixture.Http.Respond = _ => Task.FromResult(Json(SessionJson(wrongSession ? OtherId : SessionId, wrongSession ? BusinessId : OtherId)));
        var error = await Assert.ThrowsAsync<BlaaizSignaException>(() => fixture.Client.GetSessionAsync(SessionId));
        Assert.False(error.OutcomeUnknown);
        Assert.Null(error.ProviderResponse);
    }

    [Fact]
    public async Task Validated_UUIDs_are_canonicalized_before_persistence()
    {
        var fixture = new Fixture();
        fixture.Http.Respond = _ => Task.FromResult(Json(SessionJson(SessionId.ToUpperInvariant(), BusinessId.ToUpperInvariant())));
        var result = await fixture.Client.GetSessionAsync(SessionId.ToUpperInvariant());
        Assert.Equal(SessionId, result.Id);
        Assert.Equal(BusinessId, result.BusinessId);
    }

    [Fact]
    public async Task Malformed_success_after_POST_is_unknown_and_raw_error_content_is_not_retained()
    {
        var fixture = new Fixture();
        fixture.Http.Respond = _ => Task.FromResult(Json("{\"data\":\"private-document-number\"}"));
        var error = await Assert.ThrowsAsync<BlaaizSignaException>(() => fixture.Client.CreateSessionAsync(CreateJson));
        Assert.True(error.OutcomeUnknown);
        Assert.DoesNotContain("private-document-number", error.ToString());
        Assert.DoesNotContain("private-document-number", fixture.Audit.Joined);
    }

    [Fact]
    public async Task Association_has_its_own_flag_and_the_documented_endpoint_and_scope()
    {
        var fixture = new Fixture();
        fixture.Options.AllowCustomerAssociation = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Client.AssociateCustomerAsync(CustomerId, SessionId));
        Assert.Equal(0, fixture.Http.Calls);
        fixture.Options.AllowCustomerAssociation = true;
        fixture.Http.Respond = async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/external/customer/" + CustomerId + "/kyc-session", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal(SessionId, body.RootElement.GetProperty("signa_session_id").GetString());
            Assert.Single(body.RootElement.EnumerateObject());
            return Json(CustomerJson(CustomerId.ToUpperInvariant()));
        };
        var result = await fixture.Client.AssociateCustomerAsync(CustomerId, SessionId);
        Assert.Equal(CustomerId, result.Id);
        Assert.Equal("VERIFIED", result.VerificationStatus);
        Assert.Equal(new[] { "associate" }, fixture.Tokens.Calls);
    }

    [Theory]
    [InlineData("dddddddd-dddd-4ddd-8ddd-dddddddddddd", "individual", "VERIFIED")]
    [InlineData(CustomerId, "business", "VERIFIED")]
    [InlineData(CustomerId, "individual", "PENDING")]
    public async Task Association_must_return_the_expected_verified_individual(string id, string type, string status)
    {
        var fixture = new Fixture();
        fixture.Http.Respond = _ => Task.FromResult(Json(CustomerJson(id, type, status)));
        var error = await Assert.ThrowsAsync<BlaaizSignaException>(() => fixture.Client.AssociateCustomerAsync(CustomerId, SessionId));
        Assert.True(error.OutcomeUnknown);
    }

    [Fact]
    public async Task Provider_422_is_definitive_but_transport_failure_after_POST_is_unknown()
    {
        var fixture = new Fixture();
        fixture.Http.Respond = _ => Task.FromResult(Json("{\"message\":\"private-provider-error\"}", HttpStatusCode.UnprocessableEntity));
        var rejected = await Assert.ThrowsAsync<BlaaizSignaException>(() => fixture.Client.AssociateCustomerAsync(CustomerId, SessionId));
        Assert.False(rejected.OutcomeUnknown);
        Assert.DoesNotContain("private-provider-error", rejected.ToString());
        Assert.DoesNotContain("private-provider-error", fixture.Audit.Joined);
        fixture.Http.Respond = _ => throw new HttpRequestException("private-transport-details");
        var unknown = await Assert.ThrowsAsync<BlaaizSignaException>(() => fixture.Client.AssociateCustomerAsync(CustomerId, SessionId));
        Assert.True(unknown.OutcomeUnknown);
        Assert.DoesNotContain("private-transport-details", unknown.ToString());
    }

    [Fact]
    public async Task Applicant_data_uses_PII_scope_and_never_enters_audit_or_ToString()
    {
        var fixture = new Fixture();
        fixture.Http.Respond = request =>
        {
            Assert.EndsWith("/" + SessionId + "/applicant-data", request.RequestUri!.AbsolutePath);
            return Task.FromResult(Json(JsonSerializer.Serialize(new { data = new { session_id = SessionId, first_name = "PrivateGivenName", document = new { number = "private-document-number" } } })));
        };
        var applicant = await fixture.Client.GetApplicantDataAsync(SessionId);
        Assert.Equal("PrivateGivenName", applicant.FirstName);
        Assert.Equal("private-document-number", applicant.Document!.Number);
        Assert.Equal(new[] { "pii" }, fixture.Tokens.Calls);
        Assert.DoesNotContain("PrivateGivenName", applicant.ToString());
        Assert.DoesNotContain("private-document-number", fixture.Audit.Joined);
    }

    [Fact]
    public async Task Offset_timestamps_are_UTC_instants_while_calendar_dates_stay_unchanged()
    {
        var fixture = new Fixture();
        const string offset = "2030-01-02T03:04:05+01:00";
        const string zeroOffset = "2030-01-02T02:04:05+00:00";
        var expected = new DateTime(2030, 1, 2, 2, 4, 5, DateTimeKind.Utc);
        fixture.Http.Respond = request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/verification-link", StringComparison.Ordinal))
                return Task.FromResult(Json(JsonSerializer.Serialize(new { data = new { verification_link = "https://verify.example.test/private-launch", link_expires_at = offset } })));
            if (request.RequestUri.AbsolutePath.EndsWith("/applicant-data", StringComparison.Ordinal))
                return Task.FromResult(Json(JsonSerializer.Serialize(new
                {
                    data = new { session_id = SessionId, extracted_at = offset, date_of_birth = "1990-02-03", document = new { issue_date = "2020-02-03", expiry_date = "2040-02-03" } }
                })));
            var json = JsonNode.Parse(SessionJson())!;
            var data = json["data"]!.AsObject();
            data["created_at"] = offset;
            data["completed_at"] = offset;
            data["expires_at"] = zeroOffset;
            data["link_expires_at"] = offset;
            return Task.FromResult(Json(json.ToJsonString()));
        };
        var session = await fixture.Client.GetSessionAsync(SessionId);
        var link = await fixture.Client.IssueVerificationLinkAsync(SessionId);
        var applicant = await fixture.Client.GetApplicantDataAsync(SessionId);
        foreach (var value in new[] { session.CreatedAt, session.CompletedAt, session.ExpiresAt, session.LinkExpiresAt, link.LinkExpiresAt, applicant.ExtractedAt })
        {
            Assert.NotNull(value);
            Assert.Equal(DateTimeKind.Utc, value.Value.Kind);
            Assert.Equal(expected, value.Value);
        }
        Assert.Equal("1990-02-03", applicant.DateOfBirth);
        Assert.Equal("2020-02-03", applicant.Document!.IssueDate);
        Assert.Equal("2040-02-03", applicant.Document.ExpiryDate);
    }

    [Fact]
    public async Task Timezone_less_timestamps_leave_POST_outcomes_unconfirmed_without_raw_data()
    {
        var fixture = new Fixture();
        fixture.Http.Respond = _ =>
        {
            var json = JsonNode.Parse(SessionJson())!;
            json["data"]!["created_at"] = "2030-01-02T03:04:05";
            json["data"]!["private_field"] = "private-timestamp-response-data";
            return Task.FromResult(Json(json.ToJsonString()));
        };
        var create = await Assert.ThrowsAsync<BlaaizSignaException>(() => fixture.Client.CreateSessionAsync(CreateJson));
        Assert.True(create.OutcomeUnknown);
        Assert.DoesNotContain("private-timestamp-response-data", create.ToString());
        fixture.Http.Respond = _ => Task.FromResult(Json("{\"data\":{\"verification_link\":\"https://verify.example.test/private-launch\",\"link_expires_at\":\"2030-01-02T03:04:05\"}}"));
        var link = await Assert.ThrowsAsync<BlaaizSignaException>(() => fixture.Client.IssueVerificationLinkAsync(SessionId));
        Assert.True(link.OutcomeUnknown);
        Assert.DoesNotContain("private-timestamp-response-data", fixture.Audit.Joined);
    }

    [Fact]
    public async Task Explicit_Signa_scopes_are_cached_by_credential_connection_and_accept_reordered_grants()
    {
        var audit = new Audit();
        var handler = new Handler();
        var seenScopes = new List<string>();
        handler.Respond = async request =>
        {
            var body = await request.Content!.ReadAsStringAsync();
            var pairs = body.Split('&').Select(x => x.Split('=', 2)).ToDictionary(x => x[0], x => Uri.UnescapeDataString(x[1].Replace('+', ' ')));
            seenScopes.Add(pairs["scope"]);
            return Json(JsonSerializer.Serialize(new { access_token = "scoped-token-" + seenScopes.Count, expires_in = 3600, token_type = "Bearer", scope = "customer:write compliance-kyc:pii:read" }));
        };
        var options = ProviderOptions();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var tokens = new BlaaizTokenService(new Factory(handler), cache, Options.Create(options), audit);
        var first = await tokens.GetSignaCustomerAssociationAccessTokenAsync();
        Assert.Equal(first, await tokens.GetSignaCustomerAssociationAccessTokenAsync());
        Assert.Single(seenScopes);
        Assert.Equal("compliance-kyc:pii:read customer:write", seenScopes[0]);
        options.ClientSecret = "rotated-synthetic-secret";
        Assert.NotEqual(first, await tokens.GetSignaCustomerAssociationAccessTokenAsync());
        Assert.Equal(2, seenScopes.Count);
        Assert.DoesNotContain(options.ClientSecret, audit.Joined);
    }

    [Fact]
    public async Task Broader_OAuth_grants_are_rejected_instead_of_becoming_a_Signa_fallback()
    {
        var handler = new Handler { Respond = _ => Task.FromResult(Json("{\"access_token\":\"private-token\",\"expires_in\":3600,\"token_type\":\"Bearer\",\"scope\":\"full-access\"}")) };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var audit = new Audit();
        var tokens = new BlaaizTokenService(new Factory(handler), cache, Options.Create(ProviderOptions()), audit);
        await Assert.ThrowsAsync<ProviderIntegrationException>(() => tokens.GetSignaReadAccessTokenAsync());
        Assert.DoesNotContain("private-token", audit.Joined);
    }

    [Fact]
    public async Task Actual_individual_bootstrap_sends_person_facts_but_retains_only_safe_audit_metadata()
    {
        var audit = new Audit();
        var request = PrivateBootstrapRequest();
        var handler = new Handler();
        handler.Respond = async wire =>
        {
            Assert.Equal("/api/external/customer", wire.RequestUri!.AbsolutePath);
            using var data = JsonDocument.Parse(await wire.Content!.ReadAsStringAsync());
            Assert.Equal(request.FirstName, data.RootElement.GetProperty("first_name").GetString());
            Assert.Equal(request.LastName, data.RootElement.GetProperty("last_name").GetString());
            Assert.Equal(request.Email, data.RootElement.GetProperty("email").GetString());
            Assert.Equal(request.IdNumber, data.RootElement.GetProperty("id_number").GetString());
            Assert.Equal(request.DateOfBirth, data.RootElement.GetProperty("dob").GetString());
            Assert.Equal(request.Street, data.RootElement.GetProperty("street").GetString());
            return Json(JsonSerializer.Serialize(new
            {
                message = "Customer created for PrivateGivenName",
                data = new { id = CustomerId, type = "individual", verification_status = "PENDING", first_name = request.FirstName, last_name = request.LastName, email = request.Email, id_number = request.IdNumber, dob = request.DateOfBirth, street = request.Street }
            }));
        };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://provider.example.test") };
        var client = new BlaaizApiClient(http, new BootstrapTokens(), audit);
        var profileId = Guid.NewGuid();
        var result = await client.CreateCustomerAsync(request, profileId);
        Assert.Equal(CustomerId, result.Data.Data.Id);
        Assert.Equal("PENDING", result.Data.Data.VerificationStatus);
        Assert.Contains(profileId.ToString(), audit.Joined);
        Assert.Contains("has_identity_number", audit.Joined);
        Assert.Contains(CustomerId, audit.Joined);
        foreach (var value in PrivateBootstrapValues(request))
        {
            Assert.DoesNotContain(value, audit.Joined);
            Assert.DoesNotContain(value, result.RawResponseJson);
        }
    }

    [Fact]
    public async Task Actual_individual_bootstrap_error_body_and_error_message_cannot_echo_person_facts()
    {
        var audit = new Audit();
        var request = PrivateBootstrapRequest();
        var privateFacts = string.Join(" ", PrivateBootstrapValues(request));
        var handler = new Handler
        {
            Respond = _ => Task.FromResult(Json(JsonSerializer.Serialize(new
            {
                message = privateFacts,
                error_code = "PrivateDiagnosticCode",
                request_id = "PrivateDiagnosticReference",
                errors = new { first_name = new[] { privateFacts } }
            }), HttpStatusCode.UnprocessableEntity))
        };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://provider.example.test") };
        var client = new BlaaizApiClient(http, new BootstrapTokens(), audit);
        var error = await Assert.ThrowsAsync<ProviderIntegrationException>(() => client.CreateCustomerAsync(request, Guid.NewGuid()));
        Assert.Equal(422, error.ProviderStatusCode);
        Assert.NotNull(error.RequestLogId);
        Assert.Null(error.InnerException);
        Assert.Null(error.ValidationErrors);
        Assert.Null(error.ProviderErrorCode);
        Assert.Null(error.ProviderRequestReference);
        foreach (var value in PrivateBootstrapValues(request).Concat(new[] { "PrivateDiagnosticCode", "PrivateDiagnosticReference" }))
        {
            Assert.DoesNotContain(value, audit.Joined);
            Assert.DoesNotContain(value, error.ToString());
            Assert.DoesNotContain(value, error.ProviderResponse ?? "");
        }
    }

    private static BlaaizCreateCustomerRequest PrivateBootstrapRequest() => new()
    {
        FirstName = "PrivateGivenName", LastName = "PrivateFamilyName", Email = "private-person@example.test",
        Country = "NG", IdType = "passport", IdNumber = "PRIVATE-DOC-987654", Phone = "+2349876543210",
        DateOfBirth = "1981-02-03", Street = "PrivateStreetAddress", City = "PrivateCity", State = "PrivateState",
        ZipCode = "PrivatePostalCode", IdIssueDate = "2021-04-05", IdExpiryDate = "2031-04-05"
    };
    private static string[] PrivateBootstrapValues(BlaaizCreateCustomerRequest request) =>
        [request.FirstName!, request.LastName!, request.Email, request.IdNumber!, request.Phone!, request.DateOfBirth!,
         request.Street!, request.City!, request.State!, request.ZipCode!, request.IdIssueDate!, request.IdExpiryDate!];

    private static BlaaizOptions ProviderOptions() => new()
    {
        IsEnabled = true, BaseUrl = "https://provider.example.test", TokenEndpoint = "/oauth/token",
        ClientId = "synthetic-client", ClientSecret = "synthetic-client-secret"
    };

    private static string SessionJson(string id = SessionId, string businessId = BusinessId) => JsonSerializer.Serialize(new
    {
        data = new
        {
            id, business_id = businessId, customer_reference = "person_1", fulfilment_mode = "HOSTED", status = "AWAITING_INPUT",
            requirements = new[] { "DOCUMENTS", "SELFIE", "FACE_MATCH", "AML_SCREENING", "PROOF_OF_ADDRESS" },
            verification_link = "https://verify.example.test/private-launch", link_expires_at = "2030-01-01T00:00:00Z"
        }
    });
    private static string CustomerJson(string id = CustomerId, string type = "individual", string status = "VERIFIED") =>
        JsonSerializer.Serialize(new { data = new { id, type, verification_status = status } });
    private static HttpResponseMessage Json(string content, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };

    private sealed class Fixture
    {
        public readonly SignaOptions Options = new() { IsEnabled = true, AllowCustomerAssociation = true, ProviderBusinessId = BusinessId };
        public readonly BlaaizOptions Provider = ProviderOptions();
        public readonly Handler Http = new();
        public readonly Tokens Tokens = new();
        public readonly Audit Audit = new();
        public readonly Factory Factory;
        public readonly BlaaizSignaClient Client;
        public Fixture()
        {
            Factory = new Factory(Http);
            Client = new BlaaizSignaClient(Factory, Tokens, Audit, Microsoft.Extensions.Options.Options.Create(Provider), Microsoft.Extensions.Options.Options.Create(Options));
        }
    }
    private sealed class Factory(Handler handler) : IHttpClientFactory
    {
        public string? LastName { get; private set; }
        public HttpClient CreateClient(string name) { LastName = name; return new HttpClient(handler, false); }
    }
    private sealed class Handler : HttpMessageHandler
    {
        public int Calls;
        public Func<HttpRequestMessage, Task<HttpResponseMessage>> Respond = _ => Task.FromResult(Json(SessionJson()));
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { Calls++; return Respond(request); }
    }
    private sealed class Tokens : IBlaaizTokenService
    {
        public List<string> Calls { get; } = [];
        private Task<string> Scope(string value) { Calls.Add(value); return Task.FromResult("scoped-only-token"); }
        public Task<string> GetAccessTokenAsync(CancellationToken ct = default) => throw new InvalidOperationException("A general payment token must never be used.");
        public Task<string> GetSignaReadAccessTokenAsync(CancellationToken ct = default) => Scope("read");
        public Task<string> GetSignaCreateAccessTokenAsync(CancellationToken ct = default) => Scope("create");
        public Task<string> GetSignaCancelAccessTokenAsync(CancellationToken ct = default) => Scope("cancel");
        public Task<string> GetSignaPiiReadAccessTokenAsync(CancellationToken ct = default) => Scope("pii");
        public Task<string> GetSignaCustomerAssociationAccessTokenAsync(CancellationToken ct = default) => Scope("associate");
        public Task<string> GetSignaCustomerReadAccessTokenAsync(CancellationToken ct = default) => Scope("customer-read");
    }
    private sealed class PaymentOnlyTokens : IBlaaizTokenService
    {
        public bool GeneralTokenRequested;
        public Task<string> GetAccessTokenAsync(CancellationToken ct = default)
        { GeneralTokenRequested = true; return Task.FromResult("general-payment-token"); }
    }
    private sealed class BootstrapTokens : IBlaaizTokenService
    {
        public Task<string> GetAccessTokenAsync(CancellationToken ct = default) => Task.FromResult("synthetic-bootstrap-token");
    }
    private sealed class Audit : IProviderRequestAuditService
    {
        private readonly List<string> _values = [];
        public string Joined => string.Join("\n", _values);
        public Task<Guid> StartAsync(ProviderCode code, string endpoint, string method, string? headers, string? body,
            Guid? relatedTransferId = null, Guid? relatedCollectionId = null, Guid? relatedPayoutId = null, CancellationToken ct = default)
        { _values.Add((headers ?? "") + (body ?? "")); return Task.FromResult(Guid.NewGuid()); }
        public Task CompleteAsync(Guid id, int status, string? body, long duration, CancellationToken ct = default)
        { _values.Add(body ?? ""); return Task.CompletedTask; }
        public Task FailAsync(Guid id, int? status, string? body, string message, long duration, CancellationToken ct = default)
        { _values.Add((body ?? "") + message); return Task.CompletedTask; }
    }
}
