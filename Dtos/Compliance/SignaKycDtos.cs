namespace KorridorX.Dtos.Compliance;

// Deliberately contains no provider customer ID, AML list classifications or capture data.
public sealed record SignaKycStatusDto(
    Guid ApplicationId,
    Guid? AttemptId,
    string Stage,
    string? SessionStatus,
    string? AssociationStatus,
    bool IsKycApproved,
    bool VerificationEnabled,
    bool CanLaunch,
    bool CanRetry,
    bool CanCancel,
    string? Message,
    DateTime? SessionExpiresAtUtc,
    DateTime? CompletedAtUtc,
    DateTime? LastReconciledAtUtc);

public sealed record SignaKycLaunchDto(
    Guid ApplicationId,
    Guid AttemptId,
    string VerificationLink,
    DateTime? LinkExpiresAtUtc)
{
    public override string ToString() => "Owned Signa verification launch";
}
