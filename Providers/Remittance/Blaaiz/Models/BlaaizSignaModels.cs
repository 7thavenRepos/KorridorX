using System.Text.Json.Serialization;
using KorridorX.Exceptions;

namespace KorridorX.Providers.Remittance.Blaaiz.Models;

// Deliberately classes: generated record ToString output would expose launch credentials or PII.
public sealed class BlaaizSignaConnection
{
    public required Uri ApiBaseUri { get; init; }
    public required Uri TokenUri { get; init; }
    public required string ClientId { get; init; }
    public required string ProviderBusinessId { get; init; }
    public required string Fingerprint { get; init; }
    public override string ToString() => "Blaaiz Signa connection";
}

public sealed class BlaaizSignaCreateRequest
{
    [JsonPropertyName("customer_reference")] public string CustomerReference { get; set; } = "";
    [JsonPropertyName("idempotency_key")] public string IdempotencyKey { get; set; } = "";
    [JsonPropertyName("requirements")] public string[] Requirements { get; set; } = [];
    [JsonPropertyName("fulfilment_mode")] public string FulfilmentMode { get; set; } = "HOSTED";
    [JsonPropertyName("redirect_url")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RedirectUrl { get; set; }
    public override string ToString() => "Blaaiz Signa create request";
}

public sealed class BlaaizSignaSession
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("business_id")] public string BusinessId { get; set; } = "";
    [JsonPropertyName("customer_reference")] public string CustomerReference { get; set; } = "";
    [JsonPropertyName("requirements")] public string[] Requirements { get; set; } = [];
    [JsonPropertyName("fulfilment_mode")] public string FulfilmentMode { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("steps")] public BlaaizSignaSteps? Steps { get; set; }
    [JsonPropertyName("rejection")] public BlaaizSignaRejection? Rejection { get; set; }
    [JsonPropertyName("aml_screening")] public BlaaizSignaAmlScreening? AmlScreening { get; set; }
    [JsonPropertyName("expires_at")] public DateTime? ExpiresAt { get; set; }
    [JsonPropertyName("completed_at")] public DateTime? CompletedAt { get; set; }
    [JsonPropertyName("created_at")] public DateTime? CreatedAt { get; set; }
    [JsonPropertyName("verification_link")] public string? VerificationLink { get; set; }
    [JsonPropertyName("link_expires_at")] public DateTime? LinkExpiresAt { get; set; }
    [JsonIgnore] public Guid RequestLogId { get; set; }
    public override string ToString() => "Blaaiz Signa session";
}

public sealed class BlaaizSignaSteps
{
    [JsonPropertyName("documents")] public string? Documents { get; set; }
    [JsonPropertyName("selfie")] public string? Selfie { get; set; }
    [JsonPropertyName("proof_of_address")] public string? ProofOfAddress { get; set; }
}

public sealed class BlaaizSignaRejection
{
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
    public override string ToString() => "Blaaiz Signa rejection";
}

public sealed class BlaaizSignaAmlScreening
{
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("match_types")] public string[] MatchTypes { get; set; } = [];
    public override string ToString() => "Blaaiz Signa screening";
}

public sealed class BlaaizSignaLink
{
    [JsonPropertyName("verification_link")] public string VerificationLink { get; set; } = "";
    [JsonPropertyName("link_expires_at")] public DateTime? LinkExpiresAt { get; set; }
    [JsonIgnore] public Guid RequestLogId { get; set; }
    public override string ToString() => "Blaaiz Signa verification link";
}

public sealed class BlaaizSignaApplicantData
{
    [JsonPropertyName("session_id")] public string SessionId { get; set; } = "";
    [JsonPropertyName("first_name")] public string? FirstName { get; set; }
    [JsonPropertyName("middle_name")] public string? MiddleName { get; set; }
    [JsonPropertyName("last_name")] public string? LastName { get; set; }
    [JsonPropertyName("date_of_birth")] public string? DateOfBirth { get; set; }
    [JsonPropertyName("country")] public string? Country { get; set; }
    [JsonPropertyName("nationality")] public string? Nationality { get; set; }
    [JsonPropertyName("document")] public BlaaizSignaApplicantDocument? Document { get; set; }
    [JsonPropertyName("address")] public BlaaizSignaApplicantAddress? Address { get; set; }
    [JsonPropertyName("extracted_at")] public DateTime? ExtractedAt { get; set; }
    [JsonIgnore] public Guid RequestLogId { get; set; }
    public override string ToString() => "Blaaiz Signa applicant data";
}

public sealed class BlaaizSignaApplicantDocument
{
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("number")] public string? Number { get; set; }
    [JsonPropertyName("issuing_country")] public string? IssuingCountry { get; set; }
    [JsonPropertyName("issue_date")] public string? IssueDate { get; set; }
    [JsonPropertyName("expiry_date")] public string? ExpiryDate { get; set; }
    public override string ToString() => "Blaaiz Signa identity document";
}

public sealed class BlaaizSignaApplicantAddress
{
    [JsonPropertyName("line")] public string? Line { get; set; }
    [JsonPropertyName("city")] public string? City { get; set; }
    [JsonPropertyName("state")] public string? State { get; set; }
    [JsonPropertyName("postal_code")] public string? PostalCode { get; set; }
    public override string ToString() => "Blaaiz Signa applicant address";
}

public sealed class BlaaizSignaCustomer
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("business_id")] public string? BusinessId { get; set; }
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("verification_status")] public string VerificationStatus { get; set; } = "";
    [JsonIgnore] public Guid RequestLogId { get; set; }
    public override string ToString() => "Blaaiz Signa payment customer";
}

public sealed class BlaaizSignaException : ProviderIntegrationException
{
    public bool OutcomeUnknown { get; }

    public BlaaizSignaException(string message, bool outcomeUnknown, int? statusCode = null, Guid? requestLogId = null)
        : base(message, statusCode, requestLogId: requestLogId)
    {
        OutcomeUnknown = outcomeUnknown;
    }
}
