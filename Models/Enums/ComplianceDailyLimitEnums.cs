namespace KorridorX.Models.Enums;

// Subject IDs identify the named profile/customer entity, never a login user ID.
public enum ComplianceDailyLimitSubjectType
{
    CustomerProfile = 1,
    BusinessProfile = 2,
    BusinessCustomer = 3
}

public enum ComplianceDailyLimitPolicyStatus
{
    Draft = 1,
    Published = 2,
    Retired = 3
}

public enum ComplianceDailyLimitReservationStatus
{
    Reserved = 1,
    Consumed = 2,
    Released = 3
}

public enum ComplianceDailyLimitOperationType
{
    Transfer = 1,
    FiatWithdrawal = 2,
    EmbeddedPayout = 3,
    InternalTransfer = 4
}
