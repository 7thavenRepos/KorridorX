namespace KorridorX.Models.Enums;

// Local coordination is distinct from the provider's identity-session outcome.
// Verified applies only to this captured beneficial owner's identity, never KYB.
public enum BusinessOwnerSignaCoordinationStatus
{
    AwaitingProviderSession = 1,
    HandoffRecorded = 2,
    SessionBound = 3,
    Verified = 4,
    ReviewRequired = 5,
    Failed = 6,
    Superseded = 7
}
