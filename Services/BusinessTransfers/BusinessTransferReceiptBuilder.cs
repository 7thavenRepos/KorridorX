using System.Globalization;
using KorridorX.Dtos.Transfers;
using KorridorX.Models.Enums;
using KorridorX.Models.Transfers;

namespace KorridorX.Services.BusinessTransfers;

public static class BusinessTransferReceiptBuilder
{
    // Authorization and selected-business ownership are checked by the service.
    // Use the booked transfer values, never a new quote or provider balance.
    public static TransferReceiptDto Build(Transfer transfer)
    {
        if (!transfer.BusinessProfileId.HasValue || transfer.Status != TransferStatus.Completed)
            throw new InvalidOperationException("A delivery receipt is available only for a completed business transfer.");

        var bank = transfer.BusinessBeneficiaryBankAccount;
        var wallet = transfer.BusinessBeneficiaryMobileWallet;
        var destination = bank is not null
            ? (string.IsNullOrWhiteSpace(bank.AccountNumber) ? bank.Iban : bank.AccountNumber)
            : wallet?.WalletNumber;
        var masked = !string.IsNullOrWhiteSpace(destination) && destination.Length >= 4
            ? "****" + destination[^4..] : null;
        var completedAt = transfer.CompletedAt ?? transfer.TimelineEvents
            .Where(x => !x.IsDeleted && x.EventType == "TRANSFER_COMPLETED")
            .OrderByDescending(x => x.OccurredAt)
            .Select(x => (DateTime?)x.OccurredAt).FirstOrDefault();

        return new TransferReceiptDto(
            transfer.Id, transfer.Reference, "Completed",
            string.IsNullOrWhiteSpace(transfer.BusinessProfile?.BusinessName)
                ? "Business" : transfer.BusinessProfile.BusinessName,
            string.IsNullOrWhiteSpace(transfer.BusinessBeneficiary?.Name)
                ? "Recipient" : transfer.BusinessBeneficiary.Name,
            transfer.SourceCurrencyCode, Amount(transfer.SourceAmount),
            transfer.DestinationCurrencyCode, Amount(transfer.DestinationAmount),
            string.IsNullOrWhiteSpace(transfer.FeeCurrencyCode)
                ? transfer.SourceCurrencyCode : transfer.FeeCurrencyCode,
            Amount(transfer.FeeAmount), Amount(transfer.TotalPayableAmount),
            transfer.CustomerRate.ToString("0.##################", CultureInfo.InvariantCulture),
            bank?.BankName ?? wallet?.ProviderName, masked,
            transfer.CreatedAt, completedAt, DateTime.UtcNow);
    }

    private static string Amount(decimal amount) =>
        amount.ToString("0.00################", CultureInfo.InvariantCulture);
}
