namespace KorridorX.Models.Enums;

// Creating and CreationUnknown describe local orchestration, not provider states.
public enum SignaVerificationSessionStatus
{
    Creating = 1,
    Created = 2,
    AwaitingInput = 3,
    InReview = 4,
    Approved = 5,
    Rejected = 6,
    Expired = 7,
    Cancelled = 8,
    CreationUnknown = 9,
    Unknown = 99
}

// An approved identity session and a payment-customer association are separate
// outcomes. Unknown/failed association must never imply financial eligibility.
public enum SignaCustomerAssociationStatus
{
    NotStarted = 1,
    Pending = 2,
    Linking = 3,
    Linked = 4,
    Unknown = 5,
    Failed = 6,
    AlreadyVerified = 7,
    AwaitingProviderCustomer = 8
}
