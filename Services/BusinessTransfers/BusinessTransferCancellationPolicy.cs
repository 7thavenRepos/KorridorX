using KorridorX.Models.Enums;
using KorridorX.Models.FinancialCore;
using KorridorX.Models.Transfers;

namespace KorridorX.Services.BusinessTransfers;

/// <summary>One fail-closed financial eligibility check for details and cancellation.</summary>
public static class BusinessTransferCancellationPolicy
{
    public static bool CanCancel(
        Transfer transfer,
        IReadOnlyList<FinancialReservation> reservations,
        bool hasPayout,
        bool hasReceivedCollection)
    {
        if (transfer.IsDeleted || !transfer.BusinessProfileId.HasValue ||
            transfer.CustomerProfileId.HasValue || transfer.BusinessCustomerId.HasValue ||
            transfer.IsComplianceHold || transfer.IsOperationalHold ||
            transfer.Status is not (TransferStatus.PendingApproval or
                TransferStatus.PendingPayment or TransferStatus.PaymentReceived) ||
            transfer.BusinessFundingSource is not (BusinessFundingSource.BusinessWallet or
                BusinessFundingSource.ExternalCollection) ||
            hasPayout || hasReceivedCollection ||
            !string.IsNullOrWhiteSpace(transfer.ProviderTransferId) ||
            !string.IsNullOrWhiteSpace(transfer.ProviderReference) ||
            transfer.PayoutInitiatedAt.HasValue || transfer.CompletedAt.HasValue ||
            transfer.TotalPayableAmount <= 0m)
            return false;

        if (transfer.BusinessFundingSource == BusinessFundingSource.ExternalCollection)
            return transfer.Status != TransferStatus.PaymentReceived && reservations.Count == 0;

        // An unfunded transfer can be withdrawn. Once funded, only the complete,
        // untouched reservation may be released; captured money needs recovery.
        if (reservations.Count == 0)
            return transfer.Status != TransferStatus.PaymentReceived;
        if (reservations.Count != 1)
            return false;

        var reservation = reservations[0];
        var account = reservation.FinancialAccount;
        return !reservation.IsDeleted &&
            reservation.Type == FinancialReservationType.Transfer &&
            reservation.RelatedEntityType == nameof(Transfer) &&
            reservation.RelatedEntityId == transfer.Id &&
            reservation.Status == FinancialReservationStatus.Active &&
            reservation.Amount == transfer.TotalPayableAmount &&
            reservation.CapturedAmount == 0m && reservation.ReleasedAmount == 0m &&
            account is not null && !account.IsDeleted &&
            reservation.FinancialAccountId == account.Id &&
            (!transfer.SourceFinancialAccountId.HasValue || transfer.SourceFinancialAccountId == account.Id) &&
            account.OwnerType == FinancialAccountOwnerType.Business &&
            account.OwnerId == transfer.BusinessProfileId.Value &&
            account.AccountType == FinancialAccountType.Customer &&
            account.Status == FinancialAccountStatus.Active &&
            account.AssetCode == transfer.SourceCurrencyCode &&
            account.HeldBalance >= reservation.Amount && account.AvailableBalance >= 0m &&
            account.SettledBalance == account.AvailableBalance + account.HeldBalance;
    }
}
