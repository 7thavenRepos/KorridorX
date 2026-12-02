namespace KorridorX.Dtos.Compliance;

// Safe business-facing progress. Provider identifiers, captured facts and AML lists are restricted.
public sealed record BusinessOwnerSignaStatusDto(
    Guid ApplicationId,
    Guid OwnerId,
    Guid? AttemptId,
    long? Revision,
    string Stage,
    string? SessionStatus,
    bool IsIdentityVerified,
    bool VerificationEnabled,
    bool CanRequest,
    bool CanLaunch,
    bool CanRefresh,
    string? Message,
    DateTime? HandoffRecordedAtUtc,
    DateTime? SessionExpiresAtUtc,
    DateTime? CompletedAtUtc,
    DateTime? LastReconciledAtUtc);

// Delivered only to an authorised operator on explicit request with no-store headers.
public sealed record BusinessOwnerSignaHandoffDto(
    Guid ApplicationId,
    Guid OwnerId,
    Guid AttemptId,
    long Revision,
    string ProviderBusinessId,
    string ProviderCustomerId,
    string ProviderOwnerId,
    string CustomerReference,
    IReadOnlyList<string> Requirements,
    string FulfilmentMode,
    string FirstName,
    string LastName,
    DateTime DateOfBirth,
    string Email,
    string? CountryCode)
{
    public override string ToString() => "Restricted beneficial-owner verification handoff";
}

public sealed record BusinessOwnerSignaLaunchDto(Guid ApplicationId, Guid OwnerId, Guid AttemptId,
    string VerificationLink, DateTime? LinkExpiresAtUtc)
{
    public override string ToString() => "Owned beneficial-owner verification launch";
}

public sealed record BusinessOwnerSignaReasonRequestDto(string Reason);
public sealed record BusinessOwnerSignaRecordHandoffRequestDto(string Reason, string ExternalReference, long ExpectedRevision);
public sealed record BusinessOwnerSignaBindSessionRequestDto(string ProviderSessionId, string Reason, long ExpectedRevision);
public sealed record BusinessOwnerSignaSupersedeRequestDto(string Reason, long ExpectedRevision);
