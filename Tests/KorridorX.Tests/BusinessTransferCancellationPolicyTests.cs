using KorridorX.Models.Enums;
using KorridorX.Models.FinancialCore;
using KorridorX.Models.Transfers;
using KorridorX.Services.BusinessTransfers;
using Xunit;

namespace KorridorX.Tests;

public sealed class BusinessTransferCancellationPolicyTests
{
    [Theory]
    [InlineData(TransferStatus.Draft, false)]
    [InlineData(TransferStatus.Quoted, false)]
    [InlineData(TransferStatus.PendingPayment, true)]
    [InlineData(TransferStatus.PaymentReceived, true)]
    [InlineData(TransferStatus.Processing, false)]
    [InlineData(TransferStatus.PayoutInitiated, false)]
    [InlineData(TransferStatus.PayoutCompleted, false)]
    [InlineData(TransferStatus.Completed, false)]
    [InlineData(TransferStatus.Failed, false)]
    [InlineData(TransferStatus.Cancelled, false)]
    [InlineData(TransferStatus.RefundPending, false)]
    [InlineData(TransferStatus.Refunded, false)]
    [InlineData(TransferStatus.PendingApproval, true)]
    [InlineData(TransferStatus.Rejected, false)]
    [InlineData((TransferStatus)999, false)]
    public void Only_preprocessing_statuses_are_eligible(TransferStatus status, bool expected)
    {
        var (transfer, reservation) = Funded();
        transfer.Status = status;
        Assert.Equal(expected, CanCancel(transfer, reservation));
    }

    [Theory]
    [InlineData(TransferStatus.PendingApproval, BusinessFundingSource.BusinessWallet)]
    [InlineData(TransferStatus.PendingPayment, BusinessFundingSource.BusinessWallet)]
    [InlineData(TransferStatus.PendingApproval, BusinessFundingSource.ExternalCollection)]
    [InlineData(TransferStatus.PendingPayment, BusinessFundingSource.ExternalCollection)]
    public void Unfunded_pending_transfer_can_be_withdrawn(
        TransferStatus status, BusinessFundingSource source)
    {
        var (transfer, _) = Funded();
        transfer.Status = status;
        transfer.BusinessFundingSource = source;
        Assert.True(BusinessTransferCancellationPolicy.CanCancel(transfer, [], false, false));
    }

    [Theory]
    [InlineData(BusinessFundingSource.BusinessWallet)]
    [InlineData(BusinessFundingSource.ExternalCollection)]
    public void Payment_received_without_full_wallet_reservation_is_not_cancellable(BusinessFundingSource source)
    {
        var (transfer, _) = Funded();
        transfer.BusinessFundingSource = source;
        Assert.False(BusinessTransferCancellationPolicy.CanCancel(transfer, [], false, false));
    }

    [Theory]
    [InlineData("provider-id")]
    [InlineData("provider-reference")]
    [InlineData("payout-time")]
    [InlineData("payout-row")]
    public void Every_dispatch_marker_blocks_cancellation(string marker)
    {
        var (transfer, reservation) = Funded();
        if (marker == "provider-id") transfer.ProviderTransferId = "provider-id";
        if (marker == "provider-reference") transfer.ProviderReference = "provider-reference";
        if (marker == "payout-time") transfer.PayoutInitiatedAt = DateTime.UtcNow;
        Assert.False(BusinessTransferCancellationPolicy.CanCancel(
            transfer, [reservation], marker == "payout-row", false));
    }

    [Theory]
    [InlineData("captured")]
    [InlineData("released")]
    [InlineData("partial-capture")]
    [InlineData("partial-release")]
    [InlineData("fee-missing")]
    [InlineData("wrong-owner")]
    [InlineData("wrong-asset")]
    [InlineData("house-account")]
    [InlineData("insufficient-held")]
    [InlineData("unbalanced-account")]
    [InlineData("wrong-source-account")]
    [InlineData("wrong-transfer")]
    [InlineData("deleted-reservation")]
    [InlineData("frozen-account")]
    [InlineData("duplicate-reservation")]
    public void Inconsistent_or_spent_reservations_require_review(string issue)
    {
        var (transfer, reservation) = Funded();
        var account = reservation.FinancialAccount;
        switch (issue)
        {
            case "captured": reservation.Status = FinancialReservationStatus.Captured; break;
            case "released": reservation.Status = FinancialReservationStatus.Released; break;
            case "partial-capture": reservation.CapturedAmount = 1m; break;
            case "partial-release": reservation.ReleasedAmount = 1m; break;
            case "fee-missing": reservation.Amount = transfer.SourceAmount; break;
            case "wrong-owner": account.OwnerId = Guid.NewGuid(); break;
            case "wrong-asset": account.AssetCode = "GBP"; break;
            case "house-account": account.AccountType = FinancialAccountType.House; break;
            case "insufficient-held": account.HeldBalance -= 1m; account.AvailableBalance += 1m; break;
            case "unbalanced-account": account.SettledBalance += 1m; break;
            case "wrong-source-account": transfer.SourceFinancialAccountId = Guid.NewGuid(); break;
            case "wrong-transfer": reservation.RelatedEntityId = Guid.NewGuid(); break;
            case "deleted-reservation": reservation.IsDeleted = true; break;
            case "frozen-account": account.Status = FinancialAccountStatus.Frozen; break;
        }
        FinancialReservation[] reservations = issue == "duplicate-reservation"
            ? [reservation, reservation] : [reservation];
        Assert.False(BusinessTransferCancellationPolicy.CanCancel(transfer, reservations, false, false));
    }

    [Fact]
    public void Received_collection_blocks_even_a_stale_pending_transfer()
    {
        var (transfer, _) = Funded();
        transfer.Status = TransferStatus.PendingPayment;
        transfer.BusinessFundingSource = BusinessFundingSource.ExternalCollection;
        Assert.False(BusinessTransferCancellationPolicy.CanCancel(transfer, [], false, true));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Holds_are_not_released_by_self_service(bool compliance, bool operational)
    {
        var (transfer, reservation) = Funded();
        transfer.IsComplianceHold = compliance;
        transfer.IsOperationalHold = operational;
        Assert.False(CanCancel(transfer, reservation));
    }

    [Fact]
    public void Embedded_customer_wallet_does_not_use_business_wallet_cancellation()
    {
        var (transfer, reservation) = Funded();
        transfer.BusinessCustomerId = Guid.NewGuid();
        Assert.False(CanCancel(transfer, reservation));
    }

    private static bool CanCancel(Transfer transfer, FinancialReservation reservation) =>
        BusinessTransferCancellationPolicy.CanCancel(transfer, [reservation], false, false);

    private static (Transfer, FinancialReservation) Funded()
    {
        var businessId = Guid.NewGuid();
        var transfer = new Transfer {
            BusinessProfileId = businessId, BusinessFundingSource = BusinessFundingSource.BusinessWallet,
            Status = TransferStatus.PaymentReceived, SourceCurrencyCode = "NGN",
            SourceAmount = 15000m, FeeAmount = 101.50m, TotalPayableAmount = 15101.50m
        };
        var account = new FinancialAccount {
            OwnerType = FinancialAccountOwnerType.Business, OwnerId = businessId,
            AssetCode = "NGN", AccountType = FinancialAccountType.Customer,
            SettledBalance = 20000m, AvailableBalance = 4898.50m, HeldBalance = 15101.50m
        };
        var reservation = new FinancialReservation {
            FinancialAccount = account, FinancialAccountId = account.Id,
            Type = FinancialReservationType.Transfer, RelatedEntityType = nameof(Transfer),
            RelatedEntityId = transfer.Id, Amount = 15101.50m, Status = FinancialReservationStatus.Active
        };
        return (transfer, reservation);
    }
}
